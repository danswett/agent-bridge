using System.Text;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Leaf 4 of the doorbell + mailbox design (docs/design/doorbell-mailbox-delivery.md, section 1).
public sealed class DoorbellTests : IDisposable
{
    const string S = "0f8e2c1a-3b4d-4e5f-8a9b-1c2d3e4f5a6b";
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-doorbell-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 5, 20, 0, 0, TimeSpan.Zero));
    readonly List<byte[]> lines = [];
    readonly Dictionary<Guid, DeliveryQueueItem> blobs = [];
    readonly FakeComposer composer = new();
    readonly DoorbellTarget target = new(S, 42, 1234);
    long position;
    bool full;
    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }

    // Stands in for PR #5527's own-prefix proof, which is not on main yet.
    sealed class FakeComposer : IDoorbellComposer
    {
        public readonly List<string> Typed = [];
        public int Asked, Entered, Reasked;
        public DoorbellKeys Keys = DoorbellKeys.Submitted;
        public bool Proof, Unknown, Reown;
        public bool? WidthFits;
        public Action? Before, Pressed;
        public int? Columns;
        public bool CanType(string session, string text) => Columns is { } c ? text.Length <= c : WidthFits != false;
        public bool? Fits(string session, string text) => Columns is { } c ? text.Length <= c : WidthFits;
        public DoorbellKeys Type(string session, string text, Func<bool> paste, Func<bool> enter) { Before?.Invoke(); Typed.Add(text); return Keys; }
        public readonly List<(int Pid, long StartedAt)?> Recovered = [];
        public readonly List<string> Reentered = [];
        public bool? ReenterOwn(string session, string text, Func<bool> enter, (int Pid, long StartedAt)? recovered = null)
        { Reasked++; Reentered.Add(text); Recovered.Add(recovered); if (Reown && enter()) { Entered++; return true; } return false; }
        public bool? SubmitOwnPrefix(string session, string text, Func<bool> enter) { Asked++; if (Unknown) { return null; } if (Proof && enter()) { Entered++; Pressed?.Invoke(); return true; } return false; }
        public bool? Clears = false;
        public readonly List<(string Text, (int Pid, long StartedAt)? For)> Wiped = [];
        public bool? ClearOwn(string session, string text, Func<bool> clear, (int Pid, long StartedAt)? incarnation = null)
        { Wiped.Add((text, incarnation)); return Clears != false && clear() ? Clears : false; }
    }

    DeliveryQueueItem Item(bool owner = false) => new(Guid.NewGuid(), S, S, new("peer", Owner: owner), "private words",
        "account", new(42, time.GetUtcNow()), time.GetUtcNow());
    void Append(byte[] line) { if (full) { throw new IOException("disk full"); } lines.Add(line); }

    DeliveryJournal Journal(IEnumerable<byte[]>? replay = null) => new(new byte[32], Append, _ => { },
        replay?.Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!).ToArray(), time: time);

    sealed class Owned(Func<int, bool> owns) : IInputOwnership { int asked; public bool InboxOwns(string sessionId) => owns(++asked); }

    (MailboxStore, DoorbellRinger) Open(DeliveryJournal journal, MailboxCaps? caps = null, Action<string>? log = null, IInputOwnership? ownership = null,
        Func<DoorbellTarget, bool>? compactable = null)
    {
        var store = new MailboxStore(folder, journal, i => blobs.TryAdd(i.Request, i) || blobs[i.Request] == i,
            blobs.ContainsKey, id => blobs.Remove(id), () => 2L << 30, _ => { }, time, caps);
        return (store, new(store, journal, composer, time, log ?? (_ => { }), new AgentBridge.Host.Delivery.DeliveryGate(time), ownership: ownership, compactable: compactable));
    }

    string RingAndSettle(DoorbellRinger ringer)
    {
        var outcome = ringer.Ring(target, ++position);
        if (outcome == "rung") { Assert.True(ringer.Sighted(target, composer.Typed[^1], ++position)); }
        return outcome;
    }

    DoorbellLane Clear(DateTimeOffset since) => new(false, true, true, true, since);

    // inbox-contract §2: an inbox-owned session has no console input, so mail for it is never rung, probed or entered there.
    [Fact]
    public void An_inbox_owned_session_gets_no_ring_probe_or_key_even_when_the_inbox_takes_it_mid_ring()
    {
        using var journal = Journal(); var (store, ringer) = Open(journal, ownership: new Owned(_ => true));
        Assert.Equal(MailboxAdmission.Queued, store.Accept(Item(), "agent", "normal"));
        Assert.Equal("inbox-owned", ringer.Ring(target, 1));
        Assert.Null(ringer.Probe(S, "probe", () => true, () => true));
        Assert.Empty(journal.Rings(S)); Assert.Empty(composer.Typed); Assert.Equal(0, composer.Asked);

        var (_, flips) = Open(journal, ownership: new Owned(n => n > 1)); // owned from the key fence on
        Assert.Equal("not-current", flips.Ring(target, 2));
        Assert.Empty(journal.Rings(S)); Assert.Empty(composer.Typed);
    }

    [Theory, InlineData(false), InlineData(true)]
    public void A_width_refusal_stays_logged_once_when_a_widened_attempt_is_fenced_before_the_ring(bool throws)
    {
        var logs = new List<string>();
        using var journal = Journal(); var (store, ringer) = Open(journal, log: logs.Add);
        Assert.Equal(MailboxAdmission.Queued, store.Accept(Item(), "agent", "normal"));
        composer.WidthFits = false;
        Assert.Equal("doorbell-width", ringer.Ring(target, 1));
        composer.WidthFits = true;
        if (throws) { Assert.Throws<IOException>(() => ringer.Ring(target, 2, still: () => throw new IOException("fence failed"))); }
        else { Assert.Equal("not-current", ringer.Ring(target, 2, still: () => false)); }
        composer.WidthFits = false;
        Assert.Equal("doorbell-width", ringer.Ring(target, 3));
        Assert.Single(logs, l => l.StartsWith("doorbell refused: reason=width", StringComparison.Ordinal));
        Assert.Empty(journal.Rings(S)); Assert.Empty(composer.Typed);
        Assert.Equal("mailboxed", Assert.Single(journal.Mailbox(S)).State);
        composer.WidthFits = true;
        Assert.Equal("rung", ringer.Ring(target, 4));
        Assert.Single(journal.Rings(S)); Assert.Single(composer.Typed);
    }

    // #6669 slice 1: a console too narrow for the pointer keeps "accepted, not rung" once per range, across a restart too;
    // a later ring covering the mail closes it. It is kept in a keyed sidecar, so the journal an older host replays gains nothing.
    [Fact]
    public void A_width_refusal_keeps_unrung_once_per_range_outside_the_journal_and_a_covering_ring_closes_it()
    {
        var sidecar = Path.Combine(folder, "mailbox", "unrung.txt");
        int Unrung() => File.ReadAllLines(sidecar).Count(l => !l.StartsWith("mac ", StringComparison.Ordinal));
        using var journal = Journal(); var (store, ringer) = Open(journal);
        var first = Item(); store.Accept(first, "agent", "normal");
        var journaled = lines.Count;
        composer.WidthFits = false;
        Assert.Equal("doorbell-width", ringer.Ring(target, 1)); Assert.Equal("doorbell-width", ringer.Ring(target, 2));
        Assert.Equal(journaled, lines.Count);
        Assert.Equal(1, Unrung()); Assert.True(journal.MailboxOutcome(first.Request, S, first.Sender)!.Unrung);
        store.Accept(Item(), "agent", "normal"); journaled = lines.Count;
        Assert.Equal("doorbell-width", ringer.Ring(target, 3)); Assert.Equal(2, Unrung()); Assert.Equal(journaled, lines.Count);
        using (var replayed = Journal(lines))
        {
            var (_, again) = Open(replayed);
            Assert.True(replayed.MailboxOutcome(first.Request, S, first.Sender)!.Unrung);
            Assert.Equal("doorbell-width", again.Ring(target, 4)); Assert.Equal(2, Unrung()); Assert.False(replayed.MailboxDamaged);
        }
        // An altered sidecar is not authentic, so it names no mail unrung.
        File.WriteAllText(sidecar, File.ReadAllText(sidecar).Replace(" 1 ", " 2 ", StringComparison.Ordinal));
        using (var forged = Journal(lines))
        {
            Open(forged);
            Assert.False(forged.MailboxOutcome(first.Request, S, first.Sender)!.Unrung);
        }
        composer.WidthFits = true;
        Assert.Equal("rung", ringer.Ring(target, 5));
        // Q12 P2 (#8814): a recorded ring is intent, not notification; only its sighting (ring-settled) closes unrung.
        Assert.True(journal.MailboxOutcome(first.Request, S, first.Sender)!.Unrung);
        Assert.True(ringer.Sighted(target, composer.Typed[^1], 6));
        Assert.False(journal.MailboxOutcome(first.Request, S, first.Sender)!.Unrung);
        using var reopened = Journal(lines);
        Assert.False(reopened.MailboxOutcome(first.Request, S, first.Sender)!.Unrung);
    }

    // #8822 review: mail a sighted ring announced stays announced when a later, wider pointer is refused for width.
    [Fact]
    public void A_width_refusal_after_a_sighted_ring_leaves_the_announced_mail_rung()
    {
        using var journal = Journal(); var (store, ringer) = Open(journal);
        var first = Item(); store.Accept(first, "agent", "normal");
        Assert.Equal("rung", RingAndSettle(ringer));
        var second = Item(); store.Accept(second, "agent", "normal");
        composer.WidthFits = false; time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("doorbell-width", ringer.Ring(target, ++position));
        Assert.False(journal.MailboxOutcome(first.Request, S, first.Sender)!.Unrung);
        Assert.True(journal.MailboxOutcome(second.Request, S, second.Sender)!.Unrung);
    }

    // #8822 review: journal times are whole milliseconds and a ring has no journal order, so a ring sighted in the same
    // millisecond mail expired is a tie. The fixed tie rule: the ring wins, so a tie never hides mail (it reads rung).
    [Fact]
    public void A_ring_sighted_in_the_same_millisecond_mail_expired_wins_the_tie_and_the_mail_reads_rung()
    {
        using var journal = Journal(); var (store, ringer) = Open(journal);
        store.Accept(Item(), "agent", "normal");
        var expired = Item(); store.Accept(expired, "agent", "fyi");
        composer.WidthFits = false;
        Assert.Equal("doorbell-width", ringer.Ring(target, ++position));
        time.Advance(TimeSpan.FromDays(1));
        Assert.Equal(1, store.Expire(S));
        store.Accept(Item(), "agent", "normal");
        composer.WidthFits = true;
        Assert.Equal("rung", RingAndSettle(ringer));
        var ring = Assert.Single(journal.Rings(S));
        var m = journal.Mailbox(S).Single(e => e.Id == expired.Request).M;
        Assert.True(ring.First <= m && m <= ring.Last);
        Assert.False(journal.MailboxOutcome(expired.Request, S, expired.Sender)!.Unrung);
        using var replayed = Journal(lines); Open(replayed);
        Assert.False(replayed.MailboxOutcome(expired.Request, S, expired.Sender)!.Unrung);
    }

    // #8822 review: a sidecar loaded after a long downtime is pruned and rewritten, but a range naming unread mail no
    // sighted ring announced is kept however old.
    [Theory, InlineData(false), InlineData(true)]
    public void A_stale_unrung_range_is_pruned_on_load_unless_it_still_names_unannounced_mail(bool announced)
    {
        var sidecar = Path.Combine(folder, "mailbox", "unrung.txt");
        int Ranges() => File.ReadAllLines(sidecar).Count(l => !l.StartsWith("mac ", StringComparison.Ordinal));
        using var journal = Journal(); var (store, ringer) = Open(journal);
        var mail = Item(); store.Accept(mail, "agent", "normal");
        composer.WidthFits = false;
        Assert.Equal("doorbell-width", ringer.Ring(target, ++position));
        composer.WidthFits = true;
        if (announced) { Assert.Equal("rung", RingAndSettle(ringer)); }
        Assert.Equal(1, Ranges());
        time.Advance(TimeSpan.FromDays(9));
        using var reopened = Journal(lines); Open(reopened);
        Assert.Equal(announced ? 0 : 1, Ranges());
        Assert.Equal(!announced, reopened.MailboxOutcome(mail.Request, S, mail.Sender)!.Unrung);
    }

    // Q12 (#8822): a ring recorded before its keys that then fails (keys uncertain, or a crash before any key) never notified
    // anyone, so the mail it covers stays unrung, in this process and after a restart that recovers the ring pending.
    [Fact]
    public void A_covering_ring_that_parks_or_is_recovered_pending_leaves_the_mail_unrung()
    {
        using var journal = Journal(); var (store, ringer) = Open(journal);
        var first = Item(); store.Accept(first, "agent", "normal");
        composer.WidthFits = false;
        Assert.Equal("doorbell-width", ringer.Ring(target, 1));
        composer.WidthFits = true; composer.Keys = DoorbellKeys.Uncertain;
        Assert.Equal("doorbell-parked", ringer.Ring(target, 2));
        Assert.True(Assert.Single(journal.Rings(S)).Pending);
        Assert.True(journal.MailboxOutcome(first.Request, S, first.Sender)!.Unrung);
        using var recovered = Journal(lines);
        Open(recovered);
        Assert.True(Assert.Single(recovered.Rings(S)).Pending);
        Assert.True(recovered.MailboxOutcome(first.Request, S, first.Sender)!.Unrung);
    }

    // Q12 P1 (#8822 at 657e22db): an older host replaying an unrung journal record took it as mailbox damage, and its dispatch then dropped
    // another session's restored typed enqueue with its payload. Width refusals write no journal byte, so what any older reader parses is
    // the journal it already knew; read without the sidecar (an older host ignores it), nothing is damaged and the typed enqueue still delivers.
    [Fact]
    public async Task A_downgraded_reader_without_the_sidecar_sees_no_damage_and_another_sessions_typed_enqueue_still_delivers()
    {
        var b = Item() with { Target = "s2", Address = "s2" };
        byte[][] before;
        using (var journal = Journal())
        {
            journal.Write(b.Target, new DeliveryHeader(b.Sender.From, b.Request.ToString("D"), null, b.At, "normal", 0), b.Body, DeliveryState.Enqueued);
            var (store, ringer) = Open(journal);
            var a = Item(); store.Accept(a, "agent", "normal");
            before = lines.Select(l => l.ToArray()).ToArray();
            composer.WidthFits = false;
            Assert.Equal("doorbell-width", ringer.Ring(target, 1)); Assert.Equal("doorbell-width", ringer.Ring(target, 2));
            Assert.True(journal.MailboxOutcome(a.Request, S, a.Sender)!.Unrung);
        }
        Assert.Equal(before, lines);
        File.Delete(Path.Combine(folder, "mailbox", "unrung.txt"));
        using var downgraded = Journal(lines);
        Assert.False(downgraded.MailboxDamaged);
        Assert.Equal("mailboxed", Assert.Single(downgraded.Mailbox(S)).State);
        var typed = new List<string>();
        var lane = new DeliveryLaneScheduler(downgraded, new DeliveryGate(time), _ => (true, true), (_, h, _) => { typed.Add(h.Id); return Task.CompletedTask; }, _ => { }, time);
        lane.Restore([b], _ => (() => true, () => false));
        Assert.True(lane.HasPending("s2"));
        Assert.Equal(LaneResult.HandedOff, await lane.DeliverNextAsync("s2"));
        Assert.Equal([b.Request.ToString("D")], typed);
    }

    // #6669 slice 2: a console too narrow for the full pointer gets the compact one, which names no id, only when the session's own chain
    // holds no other bound session. Its re-entry and clear use its own words, its sighting settles it, and a wide console keeps the full form.
    [Fact]
    public void A_narrow_console_rings_the_compact_pointer_only_to_a_lone_session_and_its_own_words_settle_it()
    {
        var lone = false;
        using var journal = Journal(); var (store, ringer) = Open(journal, compactable: t => t == target && lone);
        store.Accept(Item(), "agent", "normal");
        composer.Columns = 100;
        Assert.Equal("doorbell-width", ringer.Ring(target, 1));
        Assert.Empty(composer.Typed);
        lone = true;
        Assert.Equal("rung", ringer.Ring(target, 2));
        var typed = Assert.Single(composer.Typed);
        Assert.Matches(@"\A\[ab:inbox r=\d+ n=1 seq=m1-m1 run: agent-bridge-host inbox read --through m1\]\z", typed);
        Assert.Equal(new DoorbellPointer(journal.Rings(S)[0].Tag, 1, 1, 1, ""), Doorbell.Parse(typed));
        time.Advance(DoorbellRinger.ParkBound + TimeSpan.FromSeconds(1));
        Assert.Equal("doorbell-parked", ringer.Check(target, new(false, true, false, false, time.GetUtcNow())));
        Assert.Equal(typed, Assert.Single(composer.Reentered));
        Assert.Contains(composer.Wiped, w => w.Text == typed);
        Assert.True(ringer.Sighted(target, typed, 3));
        Assert.True(SessionInputClear.Rung(S, typed));
        store.Accept(Item(), "agent", "normal");
        composer.Columns = 120;
        Assert.Equal("rung", ringer.Ring(target, 4, reconcile: true));
        Assert.Contains("--session-id", composer.Typed[^1]);
    }

    // A compact read binds the one live session in the reader's chain, so a nested session (another bound session's process above
    // it), an incomplete walk, an unreadable start or a stranger's process never gets the compact ring.
    [Fact]
    public void Only_a_lone_session_in_a_whole_readable_chain_of_the_hosts_own_user_is_compactable()
    {
        var at = time.GetUtcNow();
        var me = new AgentBridge.Local.PeerProcess(1234, at, "copilot") { User = "S-1-5-21-1", Level = 8192 };
        var outer = new AgentBridge.Local.PeerProcess(77, at.AddMinutes(-5), "copilot") { User = "S-1-5-21-1", Level = 8192 };
        var t = new DoorbellTarget(S, 1234, at.UtcTicks);
        AgentBridge.Local.ProcessAncestry Chain(bool complete, params AgentBridge.Local.PeerProcess[] p) => new(p, complete);
        Assert.True(Doorbell.Alone(t, Chain(true, me, outer), [], me));
        Assert.False(Doorbell.Alone(t, Chain(true, me, outer), [new(77, outer.StartedAt)], me));
        Assert.True(Doorbell.Alone(t, Chain(true, me, outer), [new(77, at)], me));
        Assert.False(Doorbell.Alone(t, Chain(false, me, outer), [], me));
        Assert.False(Doorbell.Alone(t, Chain(true, me with { StartedAt = null }, outer), [], me));
        Assert.False(Doorbell.Alone(t, Chain(true, me with { StartedAt = at.AddMinutes(1) }, outer), [], me));
        Assert.False(Doorbell.Alone(t, Chain(true, me with { User = "S-1-5-21-2" }, outer), [], me));
        Assert.False(Doorbell.Alone(t, Chain(true, me, outer), [], null));
    }

    [Fact]
    public void The_formatter_types_ids_only_within_150_characters_and_refuses_anything_it_cannot_parse_back()
    {
        // The short id (#7078) keeps the line to 105 characters at most n and range so far, so it fits a ~120-column box; the full form still parses.
        Assert.Equal("[ab:inbox r=1 n=3 seq=m120-m122 run: agent-bridge-host inbox read --session-id " + FleetSessionId.Short(S) + " --through m122]",
            Doorbell.Format(new(1, 3, 120, 122, S)));
        Assert.Equal(new DoorbellPointer(1, 3, 120, 122, S), Doorbell.Parse(Doorbell.Format(new(1, 3, 120, 122, S), full: true)!));
        var worst = Doorbell.Format(new(99, 999, 99_999_999, 99_999_999, S))!;
        Assert.Equal(129, worst.Length);
        Assert.All(worst, c => Assert.InRange(c, ' ', '~'));
        Assert.Equal(new DoorbellPointer(99, 999, 99_999_999, 99_999_999, FleetSessionId.Short(S)!), Doorbell.Parse(worst));
        Assert.All(new DoorbellPointer[] { new(1, 3, 1, 100_000_000, S), new(100, 3, 1, 2, S), new(1, 1000, 1, 2, S), new(1, 3, 5, 2, S),
            new(1, 3, 1, 2, S.ToUpperInvariant()), new(1, 3, 1, 2, "s1 --through m9") }, p => Assert.Null(Doorbell.Format(p)));
        Assert.Null(Doorbell.Parse(worst.Replace("--through m99999999", "--through m1")));
        Assert.Null(Doorbell.Parse(worst + " "));
    }

    [Fact]
    public void The_ring_record_is_flushed_before_any_key_and_owner_mail_still_rings_when_agent_mail_fills_the_cap()
    {
        using var journal = Journal();
        var unit = MailboxStore.Charge(Item());
        var (store, ringer) = Open(journal, new MailboxCaps(2 * unit + 64, unit + 64, 0));
        Assert.Equal(MailboxAdmission.Queued, store.Accept(Item(), "agent", "normal"));
        Assert.Equal(MailboxAdmission.Queued, store.Accept(Item(), "agent", "normal"));
        Assert.Equal(MailboxAdmission.StoreFull, store.Accept(Item(), "agent", "urgent"));
        Assert.Equal(MailboxAdmission.Queued, store.Accept(Item(owner: true), "owner", "normal"));
        composer.Before = () =>
        {
            Assert.Contains("\"state\":\"ring\"", Encoding.UTF8.GetString(lines[^1]));
            time.Advance(TimeSpan.FromMinutes(5));
            Assert.Equal("doorbell-parked", ringer.Check(target, Clear(time.GetUtcNow() - TimeSpan.FromHours(1))));
        };
        Assert.Equal("rung", ringer.Ring(target, 10));
        Assert.Equal(Doorbell.Format(new(0, 3, 1, 3, S)), Assert.Single(composer.Typed));
        Assert.All(lines, l => Assert.DoesNotContain("private words", Encoding.UTF8.GetString(l)));
        Assert.True(Assert.Single(journal.Rings(S)).Pending);
    }

    [Fact]
    public void Only_its_exact_text_consumed_later_in_the_same_incarnation_settles_a_ring_and_a_read_never_does()
    {
        using var journal = Journal(); var (store, ringer) = Open(journal);
        var item = Item(); store.Accept(item, "agent", "normal");
        Assert.Equal("rung", ringer.Ring(target, 10));
        var text = composer.Typed[0];
        Assert.False(ringer.Sighted(target with { Pid = 43 }, text, 11));
        Assert.False(ringer.Sighted(target, text, 10));
        Assert.False(ringer.Sighted(target, text.Replace("r=0", "r=1"), 11));
        store.Commit(S, [new(item.Request, "read")]);
        Assert.True(Assert.Single(journal.Rings(S)).Pending);
        Assert.Equal("doorbell-parked", ringer.Ring(target, 12));
        Assert.True(ringer.Sighted(target, text, 11));
        Assert.Equal("ring-settled", Assert.Single(journal.Rings(S)).State);
        Assert.Single(composer.Typed);
    }

    // A ring an earlier host typed with the full session id (before the short-id line) still settles when that line is consumed.
    [Fact]
    public void A_ring_typed_in_the_full_id_form_before_an_update_still_settles_when_consumed()
    {
        using var journal = Journal(); var (store, ringer) = Open(journal);
        store.Accept(Item(), "agent", "normal");
        Assert.Equal("rung", ringer.Ring(target, 10));
        var ring = Assert.Single(journal.Rings(S));
        var old = Doorbell.Format(new(ring.Tag, ring.N, ring.First, ring.Last, S), full: true)!;
        Assert.NotEqual(composer.Typed[0], old);
        Assert.True(ringer.Sighted(target, old, 11));
        Assert.Equal("ring-settled", Assert.Single(journal.Rings(S)).State);
    }

    [Fact]
    public void An_unanswered_doorbell_re_rings_after_10_30_60_minutes_then_hourly_and_any_committed_read_resets_it()
    {
        using var journal = Journal(); var (store, ringer) = Open(journal);
        var first = Item(); var second = Item(); store.Accept(first, "agent", "normal"); store.Accept(second, "agent", "normal");
        var third = Item(); store.Accept(third, "agent", "normal");
        void ReRings(params int[] minutes)
        {
            foreach (var m in minutes)
            {
                time.Advance(TimeSpan.FromMinutes(m) - TimeSpan.FromSeconds(1)); Assert.Equal("doorbell-waiting", RingAndSettle(ringer));
                time.Advance(TimeSpan.FromSeconds(1)); Assert.Equal("rung", RingAndSettle(ringer));
            }
        }
        Assert.Equal("rung", RingAndSettle(ringer));
        ReRings(10, 30, 60, 60);
        time.Advance(TimeSpan.FromMinutes(60)); Assert.Equal("rung", ringer.Ring(target, ++position)); time.Advance(TimeSpan.FromMinutes(5));
        store.Commit(S, [new(first.Request, "read")]); time.Advance(TimeSpan.FromMinutes(5));
        Assert.True(ringer.Sighted(target, composer.Typed[^1], ++position)); ReRings(5);
        store.Commit(S, [new(second.Request, "dropped", "purged")]);
        ReRings(30);
        store.Commit(S, [new(third.Request, "read")]);
        Assert.Equal("nothing-unread", RingAndSettle(ringer));
        store.Accept(Item(), "agent", "normal");
        Assert.Equal("rung", RingAndSettle(ringer));
        Assert.Equal(9, composer.Typed.Count);
    }

    [Fact]
    public void Fresh_mail_never_inherits_a_settled_notifications_delay_and_a_pending_hint_still_fences_it()
    {
        using var journal = Journal(); var (store, ringer) = Open(journal);
        store.Accept(Item(), "agent", "normal");
        Assert.Equal("rung", RingAndSettle(ringer));
        store.Accept(Item(), "agent", "normal");
        Assert.Null(ringer.WakeAt(S));
        Assert.Equal("rung", ringer.Ring(target, ++position));
        Assert.Equal(Doorbell.Format(new(1, 2, 1, 2, S)), composer.Typed[^1]);
        store.Accept(Item(), "agent", "normal");
        time.Advance(TimeSpan.FromHours(2));
        Assert.Equal("doorbell-parked", ringer.Ring(target, ++position));
        Assert.Equal(2, composer.Typed.Count);
        Assert.All(journal.Mailbox(S), e => Assert.Equal("mailboxed", e.State));
    }

    [Fact]
    public void Reopening_a_settled_hint_reconciles_unread_state_without_reusing_its_old_delay()
    {
        using (var journal = Journal())
        {
            var (store, ringer) = Open(journal); store.Accept(Item(), "agent", "normal");
            Assert.Equal("rung", RingAndSettle(ringer));
        }
        using var reopened = Journal(lines.ToArray()); var (_, recovered) = Open(reopened);
        Assert.Null(recovered.WakeAt(S));
        Assert.Equal("rung", RingAndSettle(recovered));
        Assert.Equal(2, composer.Typed.Count);
        Assert.Equal("mailboxed", Assert.Single(reopened.Mailbox(S)).State);
    }

    [Fact]
    public void An_unsure_doorbell_parks_the_lane_is_never_retyped_by_time_or_restart_and_takes_Enter_only_through_the_proof()
    {
        composer.Keys = DoorbellKeys.Interrupted;
        using (var journal = Journal())
        {
            var (store, ringer) = Open(journal); store.Accept(Item(), "agent", "normal");
            Assert.Equal("doorbell-parked", ringer.Ring(target, 5));
            time.Advance(TimeSpan.FromHours(1));
            var since = time.GetUtcNow() - TimeSpan.FromHours(1);
            Assert.Equal(("doorbell-parked", 1, 0), (ringer.Check(target, new(false, true, false, true, since)), composer.Asked, composer.Entered));
            Assert.Equal("doorbell-parked", ringer.Check(target, new(null, null, null, null, since)));
            Assert.Equal(("doorbell-parked", 1, 0), (ringer.Check(target, new(false, false, true, true, since)), composer.Asked, composer.Entered));
            (composer.Proof, composer.Pressed) = (true, () => { Assert.Equal("doorbell-parked", ringer.Check(target, Clear(since))); throw new IOException("Enter landed"); });
            Assert.Throws<IOException>(() => ringer.Check(target, new(false, true, false, true, since)));
            Assert.Equal(("doorbell-parked", "doorbell-parked", 2, 1),
                (ringer.Check(target, new(false, true, false, true, since)), ringer.Check(target, Clear(since)), composer.Asked, composer.Entered));
            Assert.Equal("doorbell-parked", ringer.Ring(target, 6));
        }
        using var reopened = Journal(lines.ToArray()); var (_, recovered) = Open(reopened);
        Assert.True(Assert.Single(reopened.Rings(S)).Pending);
        Assert.Equal("doorbell-parked", recovered.Ring(target, 7));
        Assert.Equal(("doorbell-parked", 2, 1, 1),
            (recovered.Check(target, new(false, true, false, true, time.GetUtcNow())), composer.Asked, composer.Entered, composer.Typed.Count));
        using var damaged = Journal(lines.Select(l => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(l).Replace("\"ring\"", "\"ring-settled\""))));
        var (_, blind) = Open(damaged);
        Assert.Equal(("doorbell-parked", "doorbell-parked", 1), (blind.Ring(target, 8), blind.Check(target, Clear(default)), composer.Typed.Count));
    }

    // A recovery Enter whose key may have landed (lost or interrupted) is spent like a landed one and never pressed again.
    [Fact]
    public void An_unknown_recovery_Enter_is_never_pressed_again()
    {
        (composer.Keys, composer.Unknown) = (DoorbellKeys.Interrupted, true);
        using var journal = Journal();
        var (store, ringer) = Open(journal); store.Accept(Item(), "agent", "normal");
        Assert.Equal(("doorbell-parked", "doorbell-parked", "doorbell-parked", 1), (ringer.Ring(target, 5), ringer.Check(target, new(false, true, false, true, time.GetUtcNow())), ringer.Check(target, new(false, true, false, true, time.GetUtcNow())), composer.Asked));
    }

    // #6191: the lane's own fence (a cancelled pass or a changed target) holds the recovery Enter; that refusal keeps it.
    [Fact]
    public void The_lanes_fence_holds_a_recovery_Enter()
    {
        (composer.Keys, composer.Proof) = (DoorbellKeys.Interrupted, true);
        using var journal = Journal();
        var (store, ringer) = Open(journal); store.Accept(Item(), "agent", "normal");
        Assert.Equal("doorbell-parked", ringer.Ring(target, 5));
        Assert.Equal(("doorbell-parked", 0), (ringer.Check(target, new(false, true, false, true, time.GetUtcNow()), () => false), composer.Entered));
        Assert.Equal(("doorbell-parked", 1), (ringer.Check(target, new(false, true, false, true, time.GetUtcNow())), composer.Entered));
    }

    [Fact]
    public void A_crash_after_the_ring_flush_retires_only_on_positive_lane_clear_and_the_next_ring_is_a_fresh_pointer()
    {
        var item = Item();
        using (var journal = Journal())
        {
            var (store, ringer) = Open(journal); store.Accept(item, "agent", "normal");
            composer.Before = () => throw new IOException("host ended before any key");
            Assert.Throws<IOException>(() => ringer.Ring(target, 5));
        }
        composer.Before = null;
        using var reopened = Journal(lines.ToArray()); var (_, recovered) = Open(reopened);
        var old = Assert.Single(reopened.Rings(S));
        var oldText = Doorbell.Format(new(old.Tag, old.N, old.First, old.Last, S))!;
        var since = time.GetUtcNow(); time.Advance(TimeSpan.FromSeconds(119));
        Assert.Equal("doorbell-parked", recovered.Check(target, Clear(since)));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("doorbell-parked", recovered.Check(target with { Pid = 43 }, Clear(since)));
        Assert.Equal("doorbell-parked", recovered.Check(target, Clear(since) with { Ended = null }));
        Assert.Equal("lane-clear", recovered.Check(target, Clear(since)));
        Assert.Equal("mailboxed", Assert.Single(reopened.Mailbox(S)).State);
        Assert.Equal(("ring-retired", "lane-clear"), (reopened.Rings(S)[0].State, reopened.Rings(S)[0].Reason));
        Assert.Equal("rung", recovered.Ring(target, 9));
        Assert.Equal(Doorbell.Format(new(old.Tag + 1, 1, 1, 1, S)), Assert.Single(composer.Typed));
        Assert.True(recovered.Sighted(target, oldText, 10));
        Assert.Equal(["ring-settled", "ring"], reopened.Rings(S).Select(r => r.State));
    }

    // Chief S54 (Dec 14, an idle lead 38 minutes behind "doorbell parked"): the bound is a flat 150 s, an unreadable box does not hold
    // it, and the pump is woken at it.
    [Fact]
    public void A_ring_parked_at_an_idle_prompt_retires_at_a_flat_bound_even_with_an_unreadable_box_so_the_doorbell_rings_again()
    {
        using var journal = Journal(); var (store, ringer) = Open(journal);
        store.Accept(Item(), "agent", "normal");
        Assert.Equal("rung", ringer.Ring(target, ++position));
        DoorbellLane Unknown() => new(false, true, true, null, time.GetUtcNow()); // the transcript cannot say whether it was taken
        for (var round = 0; round < 3; round++)
        {
            var rungAt = time.GetUtcNow();
            time.Advance(DoorbellRinger.ParkBound - TimeSpan.FromTicks(1));
            Assert.Equal(rungAt + DoorbellRinger.ParkBound, ringer.WakeAt(S));
            Assert.Equal("doorbell-parked", ringer.Check(target, Unknown()));
            time.Advance(TimeSpan.FromTicks(1));
            Assert.Equal(rungAt + DoorbellRinger.ParkBound + TimeSpan.FromSeconds(120), ringer.WakeAt(S));
            Assert.Equal("doorbell-parked", ringer.Check(target, Unknown() with { Idle = false }));
            Assert.Equal("doorbell-parked", ringer.Check(target, Unknown() with { Idle = null }));
            Assert.Equal("park-timeout", ringer.Check(target, round == 1 ? Unknown() with { ComposerEmpty = null } : Unknown()));
            Assert.Equal(("ring-retired", "lane-clear"), (journal.Rings(S)[^1].State, journal.Rings(S)[^1].Reason));
            Assert.Equal("mailboxed", Assert.Single(journal.Mailbox(S)).State);
            Assert.Equal("rung", ringer.Ring(target, ++position)); // no backoff: the third round is bounded like the first
        }
        Assert.Equal(4, composer.Typed.Count);
        time.Advance(DoorbellRinger.ParkBound - TimeSpan.FromSeconds(1)); // a clear window restarted just before the bound may finish
        var restarted = time.GetUtcNow(); time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("doorbell-parked", ringer.Check(target, Clear(restarted)));
        time.Advance(TimeSpan.FromSeconds(118));
        Assert.Equal("lane-clear", ringer.Check(target, Clear(restarted)));
        Assert.Equal("rung", ringer.Ring(target, ++position)); // but windows restarted again and again hold it no longer than bound + 120 s
        time.Advance(DoorbellRinger.ParkBound + TimeSpan.FromSeconds(120) - TimeSpan.FromTicks(1));
        Assert.Equal("doorbell-parked", ringer.Check(target, Clear(time.GetUtcNow() - TimeSpan.FromSeconds(119))));
        time.Advance(TimeSpan.FromTicks(1));
        Assert.Null(ringer.WakeAt(S));
        Assert.Equal("park-timeout", ringer.Check(target, Clear(time.GetUtcNow() - TimeSpan.FromSeconds(119))));
    }

    // Chief S54: a ring whose session lost its binding retires keyless at the same bound; another incarnation's ring is not this one's.
    [Fact]
    public void A_ring_with_no_known_binding_retires_keyless_at_the_park_bound()
    {
        using var journal = Journal(); var (store, ringer) = Open(journal);
        store.Accept(Item(), "agent", "normal");
        Assert.Equal("rung", ringer.Ring(target, ++position));
        time.Advance(DoorbellRinger.ParkBound - TimeSpan.FromTicks(1));
        Assert.Equal("doorbell-parked", ringer.Unbound(target));
        time.Advance(TimeSpan.FromTicks(1));
        Assert.Equal("doorbell-parked", ringer.Unbound(target with { Pid = 43 }));
        Assert.Equal(("park-timeout", 0, 0), (ringer.Unbound(target), composer.Asked, composer.Entered));
        Assert.Equal(("ring-retired", "lane-clear"), (journal.Rings(S)[0].State, journal.Rings(S)[0].Reason));
        Assert.Equal("mailboxed", Assert.Single(journal.Mailbox(S)).State);
        Assert.Equal(("clear", 1), (ringer.Unbound(target), composer.Typed.Count));
    }
    // Owner P0 (Dec 14): a ring whose Enter went but whose words still sit in an idle session's box is entered again past the park
    // bound, at most twice, and only through the composer's own-entered proof; a busy or unknown session gets no try, and a refused try counts.
    [Fact]
    public void A_ring_left_in_an_idle_box_is_entered_again_past_the_park_bound_at_most_twice()
    {
        using var journal = Journal(); var (store, ringer) = Open(journal);
        store.Accept(Item(), "agent", "normal");
        Assert.Equal("rung", ringer.Ring(target, ++position));
        DoorbellLane Held() => new(false, true, false, true, time.GetUtcNow()); // idle, the box not empty
        time.Advance(DoorbellRinger.ParkBound - TimeSpan.FromTicks(1));
        Assert.Equal(("doorbell-parked", 0), (ringer.Check(target, Held()), composer.Reasked));
        time.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(("doorbell-parked", 0), (ringer.Check(target, Held() with { Idle = false }), composer.Reasked));
        Assert.Equal(("doorbell-parked", 0), (ringer.Check(target, Held() with { Idle = null }), composer.Reasked));
        // Other words in the box: refused with no key; the try counts, and the bound restarts from the same last key.
        Assert.Equal(("doorbell-parked", 1, 0), (ringer.Check(target, Held()), composer.Reasked, composer.Entered));
        composer.Reown = true;
        Assert.Equal(("doorbell-parked", 2, 1), (ringer.Check(target, Held()), composer.Reasked, composer.Entered));
        Assert.Equal(("doorbell-parked", 2, 1), (ringer.Check(target, Held()), composer.Reasked, composer.Entered));
        time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(("doorbell-parked", 2, 1), (ringer.Check(target, Held()), composer.Reasked, composer.Entered));
        Assert.Equal(0, composer.Asked);
        Assert.Single(composer.Typed);
        Assert.True(Assert.Single(journal.Rings(S)).Pending);
    }

    // Chief S54 P0 (Dec 16, leads idle behind "submit deferred reason=composerNotEmpty idle=true"): a ring cut short in the paste stays
    // unsure with no words to enter, and its box held the lane for good. Past the bound, in an idle box, its own words are cleared
    // (naming the ring's incarnation) and it retires as lane-clear, so the mailbox rings afresh; a busy session gets no key.
    [Fact]
    public void A_ring_cut_short_in_the_paste_is_cleared_past_the_park_bound_and_the_mailbox_rings_again()
    {
        composer.Keys = DoorbellKeys.Interrupted; composer.Clears = true;
        var logs = new List<string>();
        using var journal = Journal(); var (store, ringer) = Open(journal, log: logs.Add);
        store.Accept(Item(), "agent", "normal");
        Assert.Equal("doorbell-parked", ringer.Ring(target, ++position)); // cut short: nothing it owns to enter
        DoorbellLane Held() => new(false, true, false, true, time.GetUtcNow());
        time.Advance(DoorbellRinger.ParkBound - TimeSpan.FromTicks(1));
        Assert.Equal(("doorbell-parked", 0), (ringer.Check(target, Held()), composer.Wiped.Count));
        time.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(("doorbell-parked", 0), (ringer.Check(target, Held() with { Idle = false }), composer.Wiped.Count));
        Assert.Equal(("doorbell-parked", 0), (ringer.Check(target, Held() with { Idle = null }), composer.Wiped.Count));
        Assert.Equal("park-cleared", ringer.Check(target, Held()));
        Assert.True(composer.Asked > 0); // its recovery Enter refused first: nothing it owns to enter
        Assert.Equal((composer.Typed[0], (42, 1234L)), Assert.Single(composer.Wiped));
        Assert.Equal(("ring-retired", "lane-clear"), (journal.Rings(S)[0].State, journal.Rings(S)[0].Reason));
        Assert.Equal("mailboxed", Assert.Single(journal.Mailbox(S)).State);
        Assert.Contains("doorbell cleared: reason=own-words-left", logs);
        composer.Keys = DoorbellKeys.Submitted;
        Assert.Equal("rung", ringer.Ring(target, ++position));
    }

    // Other words (a refusal, no key) leave the bound as it was; a clear that may have keyed spends a try and restarts it, at most twice,
    // so a box that never reads empty is not cleared again and again. A whole ring past its refused re-entry is cleared the same way.
    [Fact]
    public void A_ring_past_its_reentries_is_cleared_at_most_twice_and_other_words_get_no_key()
    {
        using var journal = Journal(); var (store, ringer) = Open(journal);
        store.Accept(Item(), "agent", "normal");
        Assert.Equal("rung", ringer.Ring(target, ++position));
        DoorbellLane Held() => new(false, true, false, true, time.GetUtcNow());
        time.Advance(DoorbellRinger.ParkBound);
        Assert.Equal(("doorbell-parked", 1, 3), (ringer.Check(target, Held()), composer.Reasked, composer.Wiped.Count)); // short, full, then compact form
        composer.Clears = null;
        Assert.Equal(("doorbell-parked", 2, 4), (ringer.Check(target, Held()), composer.Reasked, composer.Wiped.Count));
        Assert.Equal(("doorbell-parked", 4), (ringer.Check(target, Held()), composer.Wiped.Count)); // its bound restarted
        time.Advance(DoorbellRinger.ParkBound);
        Assert.Equal(("doorbell-parked", 5), (ringer.Check(target, Held()), composer.Wiped.Count));
        time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(("doorbell-parked", 5), (ringer.Check(target, Held()), composer.Wiped.Count));
        Assert.True(Assert.Single(journal.Rings(S)).Pending);
        Assert.Equal("park-timeout", ringer.Check(target, Held() with { ComposerEmpty = true })); // read empty later: the bound retires it
    }

    // Chief S54 review: at the flat bound a hundred unsighted retirements fit in about four hours; the mailbox still rings, reusing the
    // stalest tag, and the live ring takes its sighting.
    [Fact]
    public void More_than_a_hundred_unsighted_retirements_in_a_day_still_ring_with_the_stalest_tag_and_the_live_ring_takes_its_sighting()
    {
        using var journal = Journal(); var (store, ringer) = Open(journal);
        store.Accept(Item(), "agent", "normal");
        for (var i = 0; i < 100; i++)
        {
            Assert.Equal("rung", ringer.Ring(target, ++position));
            time.Advance(DoorbellRinger.ParkBound);
            Assert.Equal("park-timeout", ringer.Check(target, new(false, true, true, null, time.GetUtcNow())));
        }
        Assert.Equal("rung", ringer.Ring(target, ++position));
        Assert.Equal(composer.Typed[0], composer.Typed[^1]);
        Assert.True(ringer.Sighted(target, composer.Typed[^1], ++position));
        Assert.Equal(("ring-settled", "ring-retired"), (journal.Rings(S)[^1].State, journal.Rings(S)[0].State));
    }

    // Chief S54 (Dec 15, Eng idle 5 h across three host updates): a restart loses the in-memory proof that a ring's words were entered,
    // so its recovered ring is entered again past the bound from its record, naming the journal's incarnation for the composer to check.
    // A refused try leaves it keyless and counts; a busy box gets none, and the bound holds per host process.
    [Fact]
    public void A_ring_recovered_after_a_restart_with_its_words_in_an_idle_box_is_entered_again_naming_its_incarnation()
    {
        using (var journal = Journal())
        {
            var (store, ringer) = Open(journal); store.Accept(Item(), "agent", "normal");
            Assert.Equal("rung", ringer.Ring(target, ++position));
        }
        using var reopened = Journal(lines.ToArray()); var (_, recovered) = Open(reopened);
        DoorbellLane Held() => new(false, true, false, true, time.GetUtcNow());
        time.Advance(DoorbellRinger.ParkBound - TimeSpan.FromTicks(1));
        Assert.Equal(("doorbell-parked", 0), (recovered.Check(target, Held()), composer.Reasked));
        time.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(("doorbell-parked", 0), (recovered.Check(target, Held() with { Idle = false }), composer.Reasked));
        Assert.Equal(("doorbell-parked", 1, 0), (recovered.Check(target, Held()), composer.Reasked, composer.Entered));
        time.Advance(DoorbellRinger.ParkBound - TimeSpan.FromTicks(1));
        Assert.Equal(("doorbell-parked", 1), (recovered.Check(target, Held()), composer.Reasked)); // a refusal spaces the next try
        composer.Reown = true; time.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(("doorbell-parked", 2, 1), (recovered.Check(target, Held()), composer.Reasked, composer.Entered));
        Assert.Equal([(42, 1234L), (42, 1234L)], composer.Recovered);
        time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(("doorbell-parked", 2), (recovered.Check(target, Held()), composer.Reasked));
        Assert.Single(composer.Typed);
        Assert.True(Assert.Single(reopened.Rings(S)).Pending);
    }

    [Fact]
    public void After_a_hundred_rings_a_reused_tag_is_not_settled_by_an_older_entry_and_a_proven_end_retires_the_ring()
    {
        using var journal = Journal(); var (store, ringer) = Open(journal);
        store.Accept(Item(), "agent", "normal");
        for (var i = 0; i < 100; i++) { Assert.Equal("rung", RingAndSettle(ringer)); time.Advance(TimeSpan.FromHours(1)); }
        Assert.Equal("rung", ringer.Ring(target, ++position));
        Assert.Equal(composer.Typed[0], composer.Typed[^1]);
        Assert.False(ringer.Sighted(target, composer.Typed[0], 2));
        Assert.True(journal.Rings(S)[^1].Pending);
        Assert.Equal("doorbell-parked", ringer.Check(target with { Pid = 43 }, new(true, null, null, null, time.GetUtcNow())));
        Assert.Equal("target-ended", ringer.Check(target, new(true, null, null, null, time.GetUtcNow())));
        Assert.Equal(("ring-retired", "target-ended"), (journal.Rings(S)[^1].State, journal.Rings(S)[^1].Reason));
        Assert.Equal("mailboxed", Assert.Single(journal.Mailbox(S)).State);
    }

    [Fact]
    public async Task A_newer_ring_stays_parked_while_its_own_keys_are_in_flight_or_after_a_journal_write_fails()
    {
        (composer.Keys, composer.Proof) = (DoorbellKeys.Interrupted, true);
        using var journal = Journal(); var (store, ringer) = Open(journal); store.Accept(Item(), "agent", "normal");
        using var typing = new SemaphoreSlim(0); using var finish = new SemaphoreSlim(0);
        composer.Before = () => { composer.Before = null; typing.Release(); finish.Wait(); };
        var older = Task.Run(() => ringer.Ring(target, 5)); typing.Wait();
        Assert.Equal("target-ended", ringer.Check(target, new(true, null, null, null, time.GetUtcNow())));
        // #5968: the older ring holds the shared typing slot, so a newer ring types nothing until its keys finish.
        Assert.Equal(("composer-busy", 0), (ringer.Ring(target, 6), composer.Typed.Count));
        finish.Release(); await older;
        composer.Before = () => { time.Advance(TimeSpan.FromMinutes(3)); Assert.Equal("doorbell-parked", ringer.Check(target, Clear(default))); };
        Assert.Equal("doorbell-parked", ringer.Ring(target, 6));
        full = true;
        Assert.Throws<IOException>(() => store.Accept(Item(), "agent", "normal"));
        Assert.Equal(("doorbell-parked", 0), (ringer.Check(target, new(false, true, false, true, default)), composer.Asked));
    }
}
