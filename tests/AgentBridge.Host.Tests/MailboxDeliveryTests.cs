using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #5865 (docs/design/doorbell-mailbox-delivery.md, sections 1 and 5): the route-once decision in live lane delivery
// behind messageDelivery.mailbox, one doorbell per idle safe point for every unread message, and the re-ring.
public sealed partial class MailboxDeliveryTests : IDisposable
{
    const string S = "0f8e2c1a-3b4d-4e5f-8a9b-1c2d3e4f5a6b";
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-mailbox-delivery-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 5, 20, 0, 0, TimeSpan.Zero));
    readonly DoorbellTarget target;
    readonly FakeDoors doors = new();
    readonly ProvenReaderGate readers;
    readonly FakeComposer composer = new();
    readonly List<string> typed = [];
    readonly List<DeliveryJournal> journals = [];
    string mode = MessageDeliverySettings.All;
    Action? onMode, onAdapter; // onAdapter: inside the lane's own fence, as it reads the target's adapter
    AgentKind agent = AgentKind.Copilot;
    (bool? Idle, bool? Empty) box = (true, true);
    long position; bool current = true, revoked, recoverable = true, failAppend, failRemove; Action? onRing; string? failure, refusal;
    int fenced, unfenced; // settings fences open now, and composer reads made outside one
    readonly HashSet<Guid> gone = []; // recovered mail whose own sender's authority is revoked
    readonly HashSet<Guid> unknown = []; // recovered mail whose payload cannot be loaded, so its authority is unknown
    readonly HashSet<Guid> stale = []; // recovered mail whose own authority is not current (its sender's address or account)
    Func<string, DoorbellTarget?>? bound; // the session's live incarnation; unset, no probe runs (mailbox-default PR2)
    Func<string, bool>? fit; // the visible composer's fit for a typed handoff; unset, everything fits
    Func<MailboxEntry, bool, (Func<bool> Current, Func<bool> Revoked)?>? inherit; // a newer incarnation's rebuilt authority (#6760)

    public MailboxDeliveryTests() { readers = new(doors); target = new(S, 42, time.GetUtcNow().AddHours(-1).UtcTicks); doors.Advertise(target); }

    public void Dispose() { journals.ForEach(j => j.Dispose()); if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }

    sealed class FakeDoors : IInboxReaderAdverts
    {
        public event Action<InboxReaderAdvert>? Advertised;
        public event Action<DoorbellTarget>? Closed;
        public void Advertise(DoorbellTarget t) => Advertised?.Invoke(new(t, ProvenReaderGate.Capability, ["read"]));
        public void Close(DoorbellTarget t) => Closed?.Invoke(t);
    }

    sealed class FakeComposer : IDoorbellComposer
    {
        public readonly List<string> Typed = [];
        public Action? OnType, OnPaste; // OnType: after the ring record, before the fence at paste; OnPaste: after paste, before the Enter fence
        public bool Holding, RefuseEnter; // Holding: its own pasted line sits in the composer, so a fresh read is not empty
        public string? Foreign; // someone else's draft: as the real composer, Enter is never pressed unless the line is only its own
        public int Prefixed, Entered;
        public bool Proof; // the own-prefix proof holds; OnProof runs during its fresh read, before the final `enter` check
        public Action? OnProof;
        public bool? Fit; // the width rule: false, nothing pastes (CanType), and Fits says so
        public bool CanType(string session, string text) => Fit != false;
        public bool? Fits(string session, string text) => Fit;
        public DoorbellKeys Type(string session, string text, Func<bool> paste, Func<bool> enter)
        {
            OnType?.Invoke();
            if (!paste()) { return DoorbellKeys.NotTyped; }
            Holding = true;
            Typed.Add(text);
            OnPaste?.Invoke();
            if (RefuseEnter || Foreign is not null || !enter()) { return DoorbellKeys.Interrupted; }
            Holding = false;
            return DoorbellKeys.Submitted;
        }
        public bool? SubmitOwnPrefix(string session, string text, Func<bool> enter)
        {
            Prefixed++;
            OnProof?.Invoke();
            if (!Proof || !enter()) { return false; }
            (Entered, Holding) = (Entered + 1, false);
            return true;
        }
        public bool? Clears = false; // ClearOwn: true clears its own held words, null may have keyed but never reads empty
        public int Wiped;
        public bool? ClearOwn(string session, string text, Func<bool> clear, (int Pid, long StartedAt)? incarnation = null)
        {
            Wiped++;
            if (Clears == false || !Holding || Foreign is not null || !clear()) { return false; }
            if (Clears == true) { Holding = false; }
            return Clears;
        }
        public bool Reenters; // ReenterOwn: its own line whose Enter went is entered again
        public int Reentered;
        public bool? ReenterOwn(string session, string text, Func<bool> enter, (int Pid, long StartedAt)? recovered = null)
        {
            Reentered++;
            if (!Reenters || !Holding || Foreign is not null || !enter()) { return false; }
            Holding = false;
            return true;
        }
    }

    // #5968: parked locally as doorbell-parked, and on the fleet wire only as one of LaneErrors' closed reasons.
    static void Parked(Rig rig)
    {
        var deferral = rig.Lane.ReadDeferral(S);
        Assert.Equal("doorbell-parked", deferral?.Reason);
        Assert.True(LaneErrors.Valid(System.Text.Json.JsonSerializer.SerializeToElement(
            new { kind = "not-responding", code = "lane-parked", reason = deferral!.LaneError })));
    }

    sealed record Rig(DeliveryJournal Journal, DeliveryLaneScheduler Lane, List<byte[]> Lines, Dictionary<Guid, DeliveryQueueItem> Blobs, DoorbellRinger Ringer, DeliveryGate Gate, MailboxStore Store, MailboxDelivery? Mail);
    sealed class Fence(Action end) : IDisposable { public void Dispose() => end(); }

    readonly List<string> logged = [];
    readonly List<(string Session, string Text)> flags = [];
    AgentBridge.Host.Delivery.IInputOwnership? owners;
    sealed class OwnedByInbox(string id) : AgentBridge.Host.Delivery.IInputOwnership { public bool InboxOwns(string sessionId) => sessionId == id; }

    Rig Open(bool withMailbox = true, MailboxCaps? caps = null, string? sub = null, Rig? from = null, DeliveryQueueStore? queue = null)
    {
        var lines = from?.Lines ?? new List<byte[]>();
        var blobs = from?.Blobs ?? new Dictionary<Guid, DeliveryQueueItem>();
        var journal = new DeliveryJournal(new byte[32], l => { if (failAppend) { throw new IOException("disk full"); } lines.Add(l); }, _ => { },
            from?.Lines.Select(l => System.Text.Json.JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!).ToArray(), time: time);
        journals.Add(journal);
        var store = new MailboxStore(Path.Combine(folder, sub ?? "a"), journal, i => blobs.TryAdd(i.Request, i) || blobs[i.Request] == i,
            blobs.ContainsKey, id => { if (failRemove) { throw new IOException("locked"); } blobs.Remove(id); }, () => 2L << 30, _ => { }, time, caps);
        var gate = new DeliveryGate(time);
        var ringer = new DoorbellRinger(store, journal, composer, time, _ => { }, gate, readers.Version);
        var mail = withMailbox ? new MailboxDelivery(() => { onMode?.Invoke(); return mode; }, _ => agent, _ => false, readers, store, ringer, journal,
            _ => { onRing?.Invoke(); return ++position; }, e => recoverable && !unknown.Contains(e.Id) ? (() => current && !stale.Contains(e.Id), () => revoked || gone.Contains(e.Id)) : null,
            _ => new HashSet<Guid>()) { Current = bound, Log = logged.Add, Inherit = inherit, Ownership = owners } : null;
        var lane = new DeliveryLaneScheduler(journal, gate, _ => { unfenced += fenced == 0 ? 1 : 0; return composer.Holding ? (true, false) : box; },
            (_, _, _) => throw new InvalidOperationException("legacy dispatch"), _ => { }, time)
        {
            BeginFence = () => { fenced++; return new Fence(() => fenced--); },
            Adapter = _ => { onAdapter?.Invoke(); return agent; },
            TargetFailure = _ => failure,
            TargetRefusal = _ => refusal,
            Mailbox = mail,
            Flag = (session, text) => flags.Add((session, text)),
            QueueStore = queue,
            Log = logged.Add,
            Dispatch = (request, _) => { if (request.StillCurrent?.Invoke() != true) { return Task.FromResult(new ReplyResult(AnswerOutcome.Stale)); }
                if (fit is { } fits && request.LimitHandoff?.Invoke(fits) == false) { return Task.FromResult(new ReplyResult(AnswerOutcome.Refused)); }
                var text = request.HandoffText!();
                request.KeysGoing?.Invoke();
                typed.Add(text); return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered)); },
        };
        return new(journal, lane, lines, blobs, ringer, gate, store, mail);
    }

    DeliveryOfferStatus Offer(Rig rig, string body = "private words", bool owner = false, Guid? id = null, int pid = 42,     Func<string, bool>? budget = null, bool keep = true, string? priority = null, bool queued = false)
    {
        var request = id ?? Guid.NewGuid();
        var sender = new DeliverySender(owner ? "me" : "peer", Owner: owner);
        var item = new DeliveryQueueItem(request, S, S, sender, body, "account",
            new(pid, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow()) { Owner = queued ? new OwnerReplyAuthority("me") : null };
        return rig.Lane.Offer(request, S, sender, body, () => current, durable: keep ? item : null, composerFit: budget,
            priority: priority is null ? null : new(priority));
    }

    // #8824 Q17 (QL R11b): a resumed session inherits its unread mail on its new incarnation, but the offer's own sender trust
    // (the exact key a relay envelope verified, a live credential) still binds it; recovery alone pins only the sender's host.
    [Fact]
    public void Mail_a_resumed_session_inherits_stays_bound_to_the_sender_trust_it_was_filed_under_and_is_owed_to_the_new_incarnation()
    {
        var resumed = new DoorbellTarget(S, 43, target.StartedAt + 1);
        var now = target;
        inherit = (_, _) => (() => true, () => false); bound = _ => now;
        var rig = Open();
        var pinned = true;
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "private words", "account",
            new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, rig.Lane.Offer(item.Request, S, item.Sender, item.Body, () => current, durable: item, trust: () => pinned).State);
        current = false; doors.Close(target); doors.Advertise(resumed); now = resumed; // the resume: the filing fence is gone
        Assert.True(rig.Mail!.Readable(item, () => false));
        Assert.Equal(resumed, rig.Mail.Owed(S));
        pinned = false; // the sender is repinned to another key
        Assert.False(rig.Mail.Readable(item, () => false));
    }

    [Fact]
    public async Task With_the_setting_off_the_lane_journals_and_types_byte_for_byte_what_it_does_without_a_mailbox()
    {
        mode = MessageDeliverySettings.Off;
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        async Task<string[]> Run(Rig rig)
        {
            var statuses = ids.Select((id, i) => Offer(rig, "words " + i, owner: i == 0, id: id).ToString()).ToArray();
            Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
            return [.. statuses, .. rig.Lines.Select(Convert.ToBase64String)];
        }
        var without = await Run(Open(withMailbox: false, sub: "without"));
        var typedWithout = typed.ToArray();
        typed.Clear();
        var with = Open(sub: "with");
        Assert.Equal(without, await Run(with));
        Assert.Equal(typedWithout, typed);
        Assert.Empty(with.Blobs);
        Assert.Empty(with.Journal.Mailbox(S));
        Assert.Empty(composer.Typed);
    }

    [Fact]
    public async Task A_proven_reader_gets_mail_not_keys_and_one_doorbell_with_n_and_range_covers_every_message_queued_before_its_safe_point()
    {
        var rig = Open();
        var statuses = new[] { Offer(rig), Offer(rig, owner: true), Offer(rig) };
        Assert.All(statuses, s => Assert.Equal(DeliveryOfferState.Queued, s.State));
        Assert.Equal([1L, 2, 3], rig.Journal.Mailbox(S).Select(e => e.M));
        Assert.Empty(rig.Journal.PendingRecords(S));
        Assert.True(rig.Lane.HasPending(S));
        box = (false, true);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Empty(composer.Typed);
        onRing = () => box = (true, false);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        (box, onRing) = ((true, true), () => current = false);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        // #5968: the fence runs again at paste and Enter, after the ring record; a flip there types no key and retires the ring.
        (current, onRing, composer.OnType) = (true, null, () => box = (true, false));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        (box, composer.OnType) = ((true, true), () => current = false);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(["not-typed", "not-typed"], rig.Journal.Rings(S).Select(r => r.Reason));
        (current, composer.OnType) = (true, null);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(Doorbell.Format(new(2, 3, 1, 3, S)), Assert.Single(composer.Typed));
        Assert.Contains("--session-id " + FleetSessionId.Short(S), composer.Typed[0]);
        Assert.Empty(typed);
        Assert.False(rig.Lane.HasPending(S));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Single(composer.Typed);
        Assert.All(rig.Lines, l => Assert.DoesNotContain("private words", System.Text.Encoding.UTF8.GetString(l)));
        Assert.Equal(0, unfenced); // #5979: the fences at paste and Enter each read under their own settings fence
    }

    // #6215: the app's queued owner reply is sized at offer. One the composer cannot show is filed as owner mail where the mailbox
    // covers the session, and refused at offer (naming about how much fits) where it does not; a short one keeps the typed route.
    [Fact]
    public void A_queued_owner_reply_too_large_for_the_composer_is_filed_or_refused_at_offer_and_a_short_one_stays_typed()
    {
        var rig = Open();
        Func<string, bool> small = t => t.Length <= 400;
        var (big, shortId) = (Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal(DeliveryOfferState.Queued, Offer(rig, new string('w', 1000), owner: true, id: big, budget: small, queued: true).State);
        Assert.Equal(big, Assert.Single(rig.Journal.Mailbox(S)).Id);
        Assert.NotNull(rig.Blobs[big].Owner);
        Assert.NotEqual(DeliveryOfferState.Refused, Offer(rig, "short words", owner: true, id: shortId, budget: small, queued: true).State);
        Assert.Single(rig.Journal.Mailbox(S));
        Assert.Contains(rig.Journal.PendingRecords(S), r => r.Header.Id == shortId.ToString("D"));

        doors.Close(target);
        var refusedId = Guid.NewGuid();
        var refused = Offer(rig, new string('w', 1000), owner: true, id: refusedId, budget: small, queued: true);
        Assert.Equal((DeliveryOfferState.Refused, "tooLargeToVerify"), (refused.State, refused.Code));
        var room = int.Parse(System.Text.RegularExpressions.Regex.Match(refused.Reason ?? "", @"about (\d+) characters fit now").Groups[1].Value);
        Assert.InRange(room, 1, 399);
        Assert.Single(rig.Journal.Mailbox(S));
        Assert.DoesNotContain(rig.Journal.PendingRecords(S), r => r.Header.Id == refusedId.ToString("D"));
        // Sized only between Unicode scalars: an emoji body is refused by name, never thrown on half a surrogate pair.
        Assert.Equal("tooLargeToVerify", Offer(rig, string.Concat(Enumerable.Repeat("\U0001F600", 500)), owner: true, budget: small, queued: true).Code);
    }

    [Fact]
    public void Owner_mail_recovers_on_the_owner_queue_fence_and_is_held_without_one_never_on_a_lite_grant()
    {
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("me", Owner: true), "words", "account", new(42, time.GetUtcNow()), time.GetUtcNow());
        (Func<bool>, Func<bool>) Lite(DeliveryQueueItem _) => (() => true, () => false);
        (Func<bool>, Func<bool>) Queue(DeliveryQueueItem _) => (() => false, () => true);
        (Func<bool>, Func<bool>) Live(DeliveryQueueItem _) => (() => true, () => false);
        var on = true;
        Assert.True(AgentBridge.Host.Lite.LiteComposition.MailRecovery(Lite, () => Queue, () => on)(item with { Owner = null }).Item1());
        var owned = item with { Owner = new OwnerReplyAuthority("me") };
        Assert.True(AgentBridge.Host.Lite.LiteComposition.MailRecovery(Lite, () => Queue, () => on)(owned).Item2());
        var live = AgentBridge.Host.Lite.LiteComposition.MailRecovery(Lite, () => Live, () => on)(owned);
        Assert.True(live.Item1());
        on = false; // the lane's switch (kill or lane delivery off) holds recovered owner mail, as it holds its typed restore
        Assert.False(live.Item1());
        var held = AgentBridge.Host.Lite.LiteComposition.MailRecovery(Lite, () => null, () => true)(owned);
        Assert.False(held.Item1());
        Assert.False(held.Item2());
    }

    public static TheoryData<string> Fallbacks => new() { "unproven", "codex", "fleet-only", "other-incarnation" };

    [Theory]
    [MemberData(nameof(Fallbacks))]
    public async Task Anything_but_a_covered_proven_reader_stays_on_the_typed_route(string why)
    {
        var pid = 42;
        switch (why)
        {
            case "unproven": doors.Close(target); break; // advertised at construction, then its reader disconnected
            case "codex": agent = AgentKind.Codex; break;
            case "fleet-only": mode = MessageDeliverySettings.Fleet; break;
            default: pid = 43; break;
        }
        var rig = Open();
        Assert.Equal(DeliveryOfferState.Pending, Offer(rig, pid: pid).State);
        Assert.Empty(rig.Journal.Mailbox(S));
        Assert.Empty(rig.Blobs);
        Assert.Single(rig.Journal.PendingRecords(S));
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Single(typed);
        Assert.Empty(composer.Typed);
    }

    // Owner (Dec 14): typed words waiting behind a box that has held other text at an idle prompt for StuckAfter are flagged once, in the
    // log and to the Chief, however far apart the lane's readings are; a busy turn is not stuck, and an empty box ends the stretch.
    [Fact]
    public async Task Typed_words_behind_a_box_holding_text_for_ten_minutes_flag_a_stuck_box_once()
    {
        var rig = Open(withMailbox: false); // the typed route
        Offer(rig);
        box = (false, false); // a busy turn: not stuck however long
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        time.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        box = (true, false);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        time.Advance(DeliveryLaneScheduler.StuckAfter - TimeSpan.FromSeconds(1)); // one late reading, well past ObservationLifetime
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.DoesNotContain(logged, l => l.StartsWith("typed stuck:", StringComparison.Ordinal));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S)); // hands the flag over outside the lock
        Assert.Single(logged, l => l.StartsWith($"typed stuck: session={S} reason=composerNotEmpty pending=1 ", StringComparison.Ordinal));
        var (flaggedSession, flagText) = Assert.Single(flags);
        Assert.Equal(S, flaggedSession);
        Assert.Contains("input box stuck", flagText);
        Assert.Empty(typed);
        box = (true, true);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Contains("private words", Assert.Single(typed), StringComparison.Ordinal);
        // A later episode is its own: logged and flagged again (past the hourly limit), never carrying the first one's state.
        time.Advance(TimeSpan.FromHours(2));
        Offer(rig); box = (true, false);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Single(flags);
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(2, logged.Count(l => l.StartsWith("typed stuck:", StringComparison.Ordinal)));
        Assert.Equal(2, flags.Count);
    }

    // Owner HOLD (Dec 13 12:50 PT): an unproven covered incarnation's agent mail stays in custody, never typed as a fallback; its probe is
    // repeated every Reprobe, which leaves no ring record, and a hold still standing after StuckAfter is flagged once in the host log.
    [Fact]
    public async Task An_unproven_Copilot_incarnation_holds_its_agent_mail_and_is_probed_again_every_ten_minutes_never_typed()
    {
        var live = target; doors.Close(target); bound = _ => live;
        var rig = Open();
        Assert.Equal(DeliveryOfferState.Pending, Offer(rig).State);
        box = (true, false); // a draft: no probe yet, and nothing typed
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Empty(composer.Typed);
        box = (true, true); time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal($"[ab:inbox n=0 run: agent-bridge-host inbox read --session-id {FleetSessionId.Short(S)}]", Assert.Single(composer.Typed));
        Assert.Null(Doorbell.Parse(composer.Typed[0]));
        Assert.Empty(rig.Journal.Rings(S));
        Assert.False(rig.Lane.HasPending(S));
        Assert.Equal(time.GetUtcNow() + DeliveryLaneScheduler.ProbeWindow, rig.Lane.WakeAt(S)); // the recovery window's look first
        var since = time.GetUtcNow();
        Assert.Null(rig.Lane.ReadStuck(S)); // held, not stuck yet: the session card shows nothing
        time.Advance(DeliveryLaneScheduler.Reprobe - TimeSpan.FromSeconds(1));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Empty(typed);
        Assert.Single(logged, l => l == $"mailbox hold: session={S} reason=reader-unproven held=1");
        Assert.Single(logged, l => l.StartsWith($"mailbox stuck: session={S} reason=reader-unproven held=1 ", StringComparison.Ordinal));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(rig.Lane.HasPending(S));
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S)); // the probe again, never the words
        Assert.Equal(2, composer.Typed.Count); Assert.Empty(typed);
        Offer(rig, "later words");
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Empty(typed); Assert.Empty(rig.Journal.Rings(S));
        Assert.Single(logged, l => l.StartsWith("mailbox stuck:", StringComparison.Ordinal)); // flagged once per hold
        Assert.Equal(new MailboxStuck("reader-unproven", 2, since - TimeSpan.FromMinutes(5)), rig.Lane.ReadStuck(S)); // the card's mailboxStuck, its count now
        // ...and handed once to the Chief flag, outside the lane's lock, at the next pass; not again within the hour.
        var (flaggedSession, flagText) = Assert.Single(flags);
        Assert.Equal(S, flaggedSession);
        Assert.Contains("reason reader-unproven, 1 held", flagText);
        live = target with { Pid = 43 }; // a restarted process is probed at once
        Offer(rig, "words for the new process", pid: 43);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(3, composer.Typed.Count); Assert.Empty(typed);
        Assert.Null(rig.Lane.ReadStuck(S)); // a new hold, not stuck
    }

    // #7329 review: a granted urgent item bypasses the hold and stays on the typed route, so the card's count leaves it out.
    [Fact]
    public async Task A_granted_urgent_item_is_not_counted_as_mail_the_mailbox_holds()
    {
        doors.Close(target); bound = _ => target;
        var rig = Open();
        Offer(rig);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S)); // the probe
        var since = time.GetUtcNow();
        time.Advance(DeliveryLaneScheduler.StuckAfter);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S)); // probed again, and the hold is now stuck
        Assert.Equal(new MailboxStuck("reader-unproven", 1, since), rig.Lane.ReadStuck(S));
        var person = new DeliverySender("person", Owner: true); var audience = new GrantAudience(new string('a', 32), "profile");
        rig.Journal.ReceivingAccount = () => person.Id;
        rig.Journal.IssuePriority(new PriorityCapability(Guid.NewGuid(), "agent", new("person", audience.Device, "verified-person-proof",
            time.GetUtcNow(), new string('b', 64)), audience, time.GetUtcNow(), time.GetUtcNow().AddHours(2), 3), person, audience, () => true, time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Pending, rig.Lane.Offer(Guid.NewGuid(), S, new("agent"), "urgent words", () => true,
            priority: new("urgent", "stop wrong work"), receiver: audience).State);
        Assert.Equal(new MailboxStuck("reader-unproven", 1, since), rig.Lane.ReadStuck(S));
    }

    // #8536: the sender's receipt names why a covered session gets no doorbell: its live incarnation has no proven reader.
    [Theory]
    [InlineData("unproven", true)]
    [InlineData("proven", false)]
    [InlineData("off", false)]
    [InlineData("notFleetLaunched", false)]
    [InlineData("noIncarnation", false)]
    [InlineData("inboxOwned", false)]
    public void DoorbellOff_names_a_covered_unproven_session_and_nothing_else(string state, bool named)
    {
        bound = _ => target;
        switch (state)
        {
            case "unproven": doors.Close(target); owners = new OwnedByInbox("another"); break; // advertised at construction, then its reader disconnected
            case "off": doors.Close(target); mode = MessageDeliverySettings.Off; break;
            case "notFleetLaunched": doors.Close(target); mode = MessageDeliverySettings.Fleet; break;
            case "noIncarnation": doors.Close(target); bound = null; break;
            case "inboxOwned": doors.Close(target); owners = new OwnedByInbox(S); break; // #10374 (C): its keeper reads the inbox, not a reader
        }
        var rig = Open();
        Assert.Equal(named ? LiteDoorbell.Unproven : null, rig.Mail!.DoorbellOff(S));
    }

    [Fact]
    public async Task Owner_words_are_typed_at_once_while_a_probe_holds_agent_mail()
    {
        doors.Close(target); bound = _ => target;
        var rig = Open();
        Offer(rig);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Offer(rig, "owner words", owner: true);
        Assert.True(rig.Lane.HasPending(S));
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Contains("owner words", Assert.Single(typed));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Single(typed); Assert.Single(composer.Typed);
    }

    [Fact]
    public async Task A_probe_left_in_the_box_without_its_enter_stays_owed_and_is_submitted_as_its_own_prefix_before_the_window_starts()
    {
        doors.Close(target); bound = _ => target;
        var rig = Open();
        Offer(rig);
        composer.RefuseEnter = true;
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Single(composer.Typed); Assert.True(composer.Holding); Assert.True(rig.Lane.HasPending(S));
        (composer.RefuseEnter, composer.Proof) = (false, true); time.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(1, composer.Entered); Assert.Single(composer.Typed); Assert.False(rig.Lane.HasPending(S));
        Assert.Equal(time.GetUtcNow() + DeliveryLaneScheduler.ProbeWindow, rig.Lane.WakeAt(S)); // the recovery window's look first
        Assert.Empty(typed);
    }

    [Fact]
    public async Task Owner_words_after_a_probe_left_in_the_box_first_submit_that_probe_then_type_with_no_second_probe()
    {
        doors.Close(target); bound = _ => target;
        var rig = Open();
        Offer(rig);
        composer.RefuseEnter = true;
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Offer(rig, "owner words", owner: true);
        composer.RefuseEnter = false; // Proof false: a sure refusal of the leftover's Enter, which keeps it to recover
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Empty(typed); Assert.Equal(0, composer.Entered);
        composer.Proof = true;
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(1, composer.Entered); Assert.Empty(typed);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Contains("owner words", Assert.Single(typed)); Assert.Single(composer.Typed);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Single(typed); Assert.Single(composer.Typed);
    }

    [Fact]
    public async Task A_cleared_leftover_probe_is_never_pasted_again_ahead_of_owner_words()
    {
        doors.Close(target); bound = _ => target;
        var rig = Open();
        Offer(rig);
        composer.RefuseEnter = true;
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        (composer.RefuseEnter, composer.Holding) = (false, false); // the person cleared the box
        Offer(rig, "owner words", owner: true, keep: false); // typed at the lane's head
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Contains("owner words", Assert.Single(typed)); Assert.Single(composer.Typed);
    }

    // Owner HOLD: a reader proven while the mailbox is full does not release its held mail to typing; migration tries again every Refile.
    [Fact]
    public async Task A_proven_readers_mail_a_full_mailbox_cannot_file_is_held_never_typed()
    {
        DeliveryQueueItem Sample(string words) => new(Guid.NewGuid(), S, S, new DeliverySender("peer"), words, "account",
            new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        doors.Close(target); bound = _ => target;
        var rig = Open(caps: new MailboxCaps(MailboxStore.Charge(Sample("private words")) + 8, 0, 0));
        Offer(rig); // held in the lane while the reader is unproven
        doors.Advertise(target);
        Assert.Equal(DeliveryOfferState.Queued, Offer(rig, "other words").State); // filed: the mailbox is now full
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Empty(typed);
        Assert.Contains($"mailbox hold: session={S} reason=mailbox-unfiled held=1", logged);
        Assert.Equal(time.GetUtcNow() + DeliveryLaneScheduler.Refile, rig.Lane.WakeAt(S));
        Assert.True(rig.Lane.HasPending(S)); // the filed mail is still owed its doorbell
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S)); // the held head does not block it
        Assert.NotNull(Doorbell.Parse(Assert.Single(composer.Typed)));
        Assert.Empty(typed);
    }

    // #7243 review (P1): the last reader closing at any point of the pass that holds a full mailbox's mail never types it.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task A_reader_closing_while_a_full_mailbox_holds_its_mail_never_types_it(int read)
    {
        DeliveryQueueItem Sample(string words) => new(Guid.NewGuid(), S, S, new DeliverySender("peer"), words, "account",
            new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        doors.Close(target); bound = _ => target;
        var rig = Open(caps: new MailboxCaps(MailboxStore.Charge(Sample("private words")) + 8, 0, 0));
        Offer(rig);
        doors.Advertise(target);
        Assert.Equal(DeliveryOfferState.Queued, Offer(rig, "other words").State);
        var reads = 0;
        onMode = () => { if (++reads == read) { doors.Close(target); } };
        await rig.Lane.DeliverNextAsync(S);
        onMode = null;
        for (var pass = 0; pass < 3; pass++) { time.Advance(DeliveryLaneScheduler.Refile); await rig.Lane.DeliverNextAsync(S); }
        Assert.Empty(typed);
        Assert.DoesNotContain(composer.Typed, t => t.Contains("private words", StringComparison.Ordinal));
    }

    // #7243 review (P2): owner words typed ahead of a full mailbox's held mail do not restart its hold's stuck clock.
    [Fact]
    public async Task Owner_words_ahead_of_a_full_mailboxs_held_mail_keep_its_stuck_clock()
    {
        DeliveryQueueItem Sample(string words) => new(Guid.NewGuid(), S, S, new DeliverySender("peer"), words, "account",
            new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        doors.Close(target); bound = _ => target;
        var rig = Open(caps: new MailboxCaps(MailboxStore.Charge(Sample("private words")) + 8, 0, 0));
        Offer(rig);
        doors.Advertise(target);
        Assert.Equal(DeliveryOfferState.Queued, Offer(rig, "other words").State);
        var since = time.GetUtcNow();
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S)); // the filed mail's doorbell
        time.Advance(TimeSpan.FromMinutes(9));
        Assert.True(rig.Ringer.Sighted(target, Assert.Single(composer.Typed), position + 1)); // the reader took the doorbell
        Offer(rig, "owner words", owner: true, keep: false); // typed at the lane's head
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Contains("owner words", Assert.Single(typed));
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Single(logged, l => l.StartsWith($"mailbox hold: session={S} reason=mailbox-unfiled", StringComparison.Ordinal));
        Assert.EndsWith($"since={since:O}", Assert.Single(logged, l => l.StartsWith($"mailbox stuck: session={S} reason=mailbox-unfiled", StringComparison.Ordinal)));
        Assert.Single(typed);
    }

    // Owner HOLD: a probe that does not fit this console keeps the mail held and is tried again at the next Reprobe.
    [Fact]
    public async Task A_probe_that_cannot_fit_the_console_holds_the_mail_and_is_tried_again_later()
    {
        doors.Close(target); bound = _ => target; composer.Fit = false;
        var rig = Open();
        Offer(rig);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Empty(typed); Assert.Empty(composer.Typed); Assert.False(rig.Lane.HasPending(S));
        Assert.Contains($"mailbox hold: session={S} reason=probe-unfit held=1", logged);
        composer.Fit = true; time.Advance(DeliveryLaneScheduler.Reprobe);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Single(composer.Typed); Assert.Empty(typed);
    }

    [Theory, InlineData("off"), InlineData("fleet-only"), InlineData("codex"), InlineData("proven"), InlineData("no-mailbox")]
    public async Task Only_a_covered_unproven_Copilot_or_Claude_incarnation_with_a_mailbox_is_probed(string why)
    {
        bound = _ => target;
        if (why != "proven") { doors.Close(target); }
        (mode, agent) = (why == "off" ? MessageDeliverySettings.Off : why == "fleet-only" ? MessageDeliverySettings.Fleet : mode, why == "codex" ? AgentKind.Codex : agent);
        var rig = Open(withMailbox: why != "no-mailbox");
        Offer(rig);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.DoesNotContain(Doorbell.Probe(S), composer.Typed);
        Assert.Equal(why == "proven" ? 0 : 1, typed.Count);
    }

    [Fact]
    public async Task Fresh_mail_and_a_reconnected_reader_reconcile_without_inheriting_a_settled_hint_delay()
    {
        var rig = Open();
        Offer(rig);
        await rig.Lane.DeliverNextAsync(S);
        Assert.True(rig.Ringer.Sighted(target, composer.Typed[0], ++position));
        Assert.False(rig.Lane.HasPending(S));
        Offer(rig);
        Assert.True(rig.Lane.HasPending(S));
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(Doorbell.Format(new(1, 2, 1, 2, S)), composer.Typed[^1]);
        Assert.True(rig.Ringer.Sighted(target, composer.Typed[^1], ++position));
        doors.Close(target);
        time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(2, composer.Typed.Count);
        Assert.False(rig.Lane.HasPending(S));
        doors.Advertise(target);
        Assert.True(rig.Lane.HasPending(S));
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.True(rig.Ringer.Sighted(target, composer.Typed[^1], ++position));
        doors.Advertise(target); // repeated proof is not a reconnect
        Assert.False(rig.Lane.HasPending(S));
        Assert.Equal(3, composer.Typed.Count);
        foreach (var e in rig.Journal.Mailbox(S)) { rig.Store.Commit(S, [new(e.Id, "read")]); }
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(3, composer.Typed.Count);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_manual_or_interrupted_hint_that_settles_does_not_trigger_an_immediate_duplicate(bool manual)
    {
        var rig = Open(); Offer(rig);
        if (manual) { Assert.Equal("rung", rig.Ringer.Ring(target, ++position)); }
        else
        {
            composer.RefuseEnter = true;
            Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
            composer.RefuseEnter = false; composer.Holding = false;
        }
        Assert.True(rig.Ringer.Sighted(target, Assert.Single(composer.Typed), ++position));
        Assert.False(rig.Lane.HasPending(S));
        Assert.Equal(time.GetUtcNow().AddMinutes(10), rig.Mail!.WakeAt(S));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Single(composer.Typed);
    }

    sealed class NoSessions(SessionProcess? process = null) : AgentBridge.Host.Core.ISessionSource
    {
        public SessionProcess? Process { get => process; set => process = value; } // a resume replaces it
        public long Revision => 0;
        public event EventHandler<AgentBridge.Host.Core.SessionChange>? Changed;
        public void Raise() => Changed?.Invoke(this, new(AgentBridge.Host.Core.SessionChangeKind.Upserted, S, null, 1));
        public IReadOnlyList<Session> Snapshot() => [];
        public Session? Get(string id) => id == S && process is not null ? new() { Id = S, Agent = AgentKind.Copilot,
            ProcessId = process.Id, Status = SessionStatus.Idle, Activity = new(),
            StatusSince = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch } : null;
        public SessionProcess? ProcessOf(string id) => id == S ? process : null;
        public SessionList List(string? cursor = null) => throw new NotSupportedException();
        public AgentBridge.Host.Core.SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class NoReplies : ISessionReplier, IConsoleInjector
    {
        public bool Available => true;
        public Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer = null, CancellationToken cancellationToken = default,
            DeliveryWatch? watch = null) => throw new InvalidOperationException("typed");
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("keys");
    }

    // #6335: the person paths' submit seam. Off (or a mode this host lacks, even stopped), unwired, failed to open, lane off or
    // an unproven reader keeps 6191's typed route, even over a full store; a proven reader is mailed, and so is a store refusal
    // the lane records with its code; a stopped live mailbox refuses. A pump stopped before the lane first resolved never opened
    // the mailbox, so the setting alone decides: off types, on refuses.
    [Theory]
    [InlineData("off", "Typed"), InlineData("unknown-mode", "Typed"), InlineData("unwired", "Typed")]
    [InlineData("lane-off", "Typed"), InlineData("unproven", "Typed"), InlineData("all", "Mailbox")]
    [InlineData("full", "Mailbox"), InlineData("failed-open", "Typed"), InlineData("off-stopped", "Typed"), InlineData("stopped", "Refused")]
    [InlineData("off-unstarted", "Typed"), InlineData("unstarted", "Refused")]
    public void A_person_reply_is_mailed_only_for_a_covered_proven_reader_and_otherwise_keeps_the_typed_route(string why, string route)
    {
        mode = why switch { "off" or "off-stopped" or "off-unstarted" => MessageDeliverySettings.Off, "unknown-mode" => "later", _ => MessageDeliverySettings.All };
        if (why == "unproven") { doors.Close(target); }
        var gate = new DeliveryGate(time);
        using var lane = new AgentBridge.Host.Lite.LaneComposition(() => new() { LaneDelivery = why != "lane-off" }, () => true, gate, new NoReplies(),
            new((_, _) => Task.FromResult(box), time), folder, _ => { }, time, () => new DeliveryJournal(new byte[32], _ => { }, _ => { }, time: time),
            () => new DeliveryJournal(new byte[32], _ => { }, _ => { }))
        {
            OpenMailbox = why == "unwired" ? null : (journal, _) =>
            {
                if (why == "failed-open") { return null; }
                var store = new MailboxStore(Path.Combine(folder, "route"), journal, _ => true, _ => false, _ => { }, () => 2L << 30, _ => { }, time,
                    why is "full" or "unknown-mode" ? new MailboxCaps(64, 0, 0) : null);
                return new MailboxDelivery(() => mode, _ => agent, _ => false, readers, store, new DoorbellRinger(store, journal, composer, time, _ => { }, gate, readers.Version),
                    journal, _ => ++position, _ => null, _ => new HashSet<Guid>());
            },
            MailboxOff = () => MailboxDelivery.IsOff(mode),
        };
        if (why.EndsWith("stopped")) { lane.Resolve(); lane.ObservePump(() => false); }
        if (why.EndsWith("unstarted")) { lane.ObservePump(() => false); }
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new DeliverySender("me", Owner: true), "private words", "account",
            new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        Assert.Equal(route, ((AgentBridge.Host.Lite.IPersonMailbox)lane).PersonRoute(item).ToString());
        Assert.Empty(composer.Typed);
    }

    // #6335 review: the person route only asks whether the store would fit the offer; a retained read blob that admission
    // would trim to make room stays until an offer is actually admitted. Room only a trim would make is not counted, so an
    // unproven reader's lookup goes to the lane, whose offer trims under its lock, even when that trim would fail.
    [Theory, InlineData(true), InlineData(false)]
    public void A_person_route_lookup_never_trims_a_retained_blob(bool proven)
    {
        if (!proven) { doors.Close(target); }
        var gate = new DeliveryGate(time); var removed = new List<Guid>(); MailboxStore? store = null;
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new DeliverySender("me", Owner: true), "private words", "account",
            new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        var old = item with { Request = Guid.NewGuid() }; var unit = MailboxStore.Charge(item);
        using var lane = new AgentBridge.Host.Lite.LaneComposition(() => new() { LaneDelivery = true }, () => true, gate, new NoReplies(),
            new((_, _) => Task.FromResult(box), time), folder, _ => { }, time, () => new DeliveryJournal(new byte[32], _ => { }, _ => { }, time: time),
            () => new DeliveryJournal(new byte[32], _ => { }, _ => { }))
        {
            OpenMailbox = (journal, _) =>
            {
                store = new MailboxStore(Path.Combine(folder, "route"), journal, _ => true, _ => false, id => { if (!proven) { throw new IOException("locked"); } removed.Add(id); }, () => 2L << 30, _ => { }, time,
                    new MailboxCaps(unit + 8, 0, 0));
                return new MailboxDelivery(() => mode, _ => agent, _ => false, readers, store, new DoorbellRinger(store, journal, composer, time, _ => { }, gate, readers.Version),
                    journal, _ => ++position, _ => null, _ => new HashSet<Guid>());
            },
            MailboxOff = () => MailboxDelivery.IsOff(mode),
        };
        lane.Resolve();
        Assert.Equal(MailboxAdmission.Queued, store!.Accept(old, "owner", "normal")); store.Commit(S, [new(old.Request, "read")]);
        Assert.Equal(MessageRoute.Mailbox, ((AgentBridge.Host.Lite.IPersonMailbox)lane).PersonRoute(item));
        Assert.Empty(removed);
        if (!proven) { return; }
        Assert.Equal(MailboxAdmission.Queued, store.Accept(item, "owner", "normal"));
        Assert.Equal([old.Request], removed);
    }

    // #5979 F4: no event says when a Submitted ring's proof window closes or a re-ring falls due, so the pump keeps one bounded
    // look for each; unchanged mail's reminder delay is not pending work. Fresh mail must wake immediately.
    // #5984: a pump replaced inside either window recovers that look.
    [Theory, InlineData(false, false), InlineData(true, false), InlineData(false, true)]
    public async Task The_pump_recovers_proof_and_reminder_timers_but_fresh_mail_bypasses_the_reminder(bool replace, bool abort)
    {
        var (reads, gate, blobs) = (0, new DeliveryGate(time), new Dictionary<Guid, DeliveryQueueItem>());
        DoorbellRinger? ringer = null;
        using var lane = new AgentBridge.Host.Lite.LaneComposition(() => new() { LaneDelivery = true }, () => true, gate, new NoReplies(),
            new((_, _) => { Interlocked.Increment(ref reads); return Task.FromResult(composer.Holding ? (true, false) : box); }, time),
            folder, _ => { }, time, () => new DeliveryJournal(new byte[32], _ => { }, _ => { }, time: time), () => new DeliveryJournal(new byte[32], _ => { }, _ => { }),
            recovery: _ => (() => current, () => revoked))
        {
            OpenMailbox = (journal, _) =>
            {
                var store = new MailboxStore(Path.Combine(folder, "pump"), journal, i => blobs.TryAdd(i.Request, i), blobs.ContainsKey,
                    id => blobs.Remove(id), () => 2L << 30, _ => { }, time, null);
                ringer = new DoorbellRinger(store, journal, composer, time, _ => { }, gate, readers.Version);
                return new MailboxDelivery(() => mode, _ => agent, _ => false, readers, store, ringer, journal, _ => ++position,
                    _ => (() => current, () => revoked), _ => new HashSet<Guid>());
            },
        };
        var sessions = new NoSessions();
        var pump = new DeliveryDispatchPump(lane, sessions, _ => { });
        async Task Replace()
        {
            if (replace) { await pump.DisposeAsync(); pump = new(lane, sessions, _ => { }); }
            if (abort)
            {
                Assert.False(lane.HasPending(S));
                Assert.NotNull(lane.WakeAt(S));
                pump.BeginStop(); pump.AbortStop();
            }
        }
        DeliveryOfferState Mail()
        {
            var (request, sender) = (Guid.NewGuid(), new DeliverySender("peer"));
            var item = new DeliveryQueueItem(request, S, S, sender, "private words", "account",
                new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
            return lane.Offer(request, S, sender, "private words", () => current, durable: item).State;
        }
        try
        {
            Assert.Equal(DeliveryOfferState.Queued, Mail());
            await pump.WhenIdleAsync();
            Assert.Single(composer.Typed);
            await Replace();
            var seen = reads;
            time.Advance(TimeSpan.FromSeconds(10)); await pump.WhenIdleAsync();
            Assert.True(reads > seen); // unsighted at the deadline: the pump observes it as parked
            Assert.True(ringer!.Sighted(target, composer.Typed[0], ++position));
            time.Advance(TimeSpan.FromSeconds(2)); await pump.WhenIdleAsync();
            seen = reads;
            await Replace();
            time.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(3)); await pump.WhenIdleAsync();
            Assert.Equal(seen, reads);
            Assert.Single(composer.Typed);
            time.Advance(TimeSpan.FromSeconds(1)); await pump.WhenIdleAsync();
            Assert.Equal(Doorbell.Format(new(1, 1, 1, 1, S)), composer.Typed[^1]);
            Assert.True(ringer.Sighted(target, composer.Typed[^1], ++position));
            Assert.Equal(DeliveryOfferState.Queued, Mail()); await pump.WhenIdleAsync();
            Assert.Equal(Doorbell.Format(new(2, 2, 1, 2, S)), composer.Typed[^1]);
            Assert.True(ringer.Sighted(target, composer.Typed[^1], ++position));
            doors.Close(target); doors.Advertise(target); await pump.WhenIdleAsync();
            Assert.Equal(Doorbell.Format(new(3, 2, 1, 2, S)), composer.Typed[^1]);
            doors.Advertise(target); await pump.WhenIdleAsync();
            Assert.Equal(4, composer.Typed.Count);
        }
        finally { await pump.DisposeAsync(); }
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_full_store_refuses_both_routes_with_a_named_code_and_types_nothing(bool proven)
    {
        if (!proven) { doors.Close(target); }
        var rig = Open(caps: new MailboxCaps(64, 0, 0));
        var status = Offer(rig);
        Assert.Equal(DeliveryOfferState.Refused, status.State);
        Assert.Equal("storeFull", status.Code);
        Assert.Empty(rig.Journal.PendingRecords(S));
        Assert.False(rig.Lane.HasPending(S));
        Assert.Empty(typed);
        Assert.Empty(composer.Typed);
    }

    [Fact]
    public async Task Filed_mail_keeps_its_mailbox_receipt_with_no_typed_deferral_however_long_it_waits()
    {
        var rig = Open();
        var id = Guid.NewGuid();
        Assert.Equal(DeliveryOfferState.Queued, Offer(rig, id: id).State);
        box = (false, true);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        time.Advance(TimeSpan.FromMinutes(5));
        var status = rig.Lane.Query(id, S, new("peer"));
        Assert.Equal((DeliveryOfferState.Queued, "Mailbox: queued.", false, null), (status.State, status.Reason, status.Overdue, status.Deferral));
    }

    // #6809 A2: MailboxStore.Accept saves the payload, then journals `mailboxed`, before the route answers queued, so it is durable.
    [Fact]
    public void Filed_mail_answers_a_durable_queued_only_after_its_payload_and_journal_record_are_saved()
    {
        var rig = Open();
        var id = Guid.NewGuid();
        var status = Offer(rig, id: id);
        Assert.Equal((DeliveryOfferState.Queued, true, true), (status.State, rig.Blobs.ContainsKey(id), rig.Journal.MailboxOwns(id)));
        Assert.True(AgentBridge.Host.Lite.LiteDeliver.FromLane(status).Durable);
    }
    [Fact]
    public void A_retry_of_filed_mail_is_answered_from_the_mailbox_after_the_proof_closes_and_a_changed_body_is_refused()
    {
        var rig = Open();
        var id = Guid.NewGuid();
        Assert.Equal(DeliveryOfferState.Queued, Offer(rig, id: id).State);
        doors.Close(target);
        Assert.Equal(S, rig.Lane.BoundTarget(id, new("peer")));
        Assert.Equal(DeliveryOfferState.Queued, Offer(rig, id: id).State);
        Assert.Equal(DeliveryOfferState.Refused, Offer(rig, "other words", id: id).State);
        Assert.Equal(DeliveryOfferState.Queued, Offer(rig, id: id, keep: false).State);
        Assert.Equal(DeliveryOfferState.Refused, Offer(rig, "other words", id: id, keep: false).State);
        Assert.False(rig.Lane.Uncertain);
        Assert.Empty(rig.Journal.PendingRecords(S));
        Assert.Single(rig.Journal.Mailbox(S));
    }

    // #5979 F3: filed mail whose outcome is unproven (an uncertain journal) or held (damaged replay) waits, for a query and an
    // unchanged retry alike; another sender, target or body is still refused. F5 (#5930's named reason): damaged history refuses a
    // fresh agent offer as mailbox-damaged before any journal write, so nothing is typed and no uncertainty is latched.
    [Theory, InlineData(true), InlineData(false)]
    public async Task Filed_mail_with_an_unavailable_outcome_waits_and_damaged_history_refuses_new_offers_without_a_write(bool damaged)
    {
        var before = Open();
        var (id, other) = (Guid.NewGuid(), Guid.NewGuid());
        (_, _) = (Offer(before, id: id), Offer(before, id: other));
        var forged = before.Lines.FindIndex(l => System.Text.Encoding.UTF8.GetString(l).Contains(other.ToString("D")));
        if (damaged) { before.Lines[forged] = System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(before.Lines[forged]).Replace(other.ToString("D"), Guid.NewGuid().ToString("D"))); }
        var rig = Open(from: before);
        if (!damaged)
        {
            (revoked, failAppend) = (true, true);
            await rig.Lane.DeliverNextAsync(S);
            (revoked, failAppend) = (false, false);
            Assert.True(rig.Journal.Uncertain);
        }
        Assert.Equal(DeliveryOfferState.Pending, rig.Lane.Query(id, S, new("peer")).State);
        Assert.Equal(DeliveryOfferState.Pending, Offer(rig, id: id).State);
        Assert.Equal(DeliveryOfferState.Pending, Offer(rig, id: id, keep: false).State);
        Assert.Equal(DeliveryOfferState.Refused, Offer(rig, "other words", id: id).State);
        Assert.Equal(DeliveryOfferState.Refused, rig.Lane.Query(id, S, new("other")).State);
        Assert.Equal(DeliveryOfferState.Refused, rig.Lane.Query(id, S, new("peer", Owner: true)).State);
        if (!damaged) { return; }
        var lines = rig.Lines.Count;
        var fresh = Offer(rig);
        // #5930 supersedes the F5 code: one damage refusal path, named mailbox-damaged, and owner words are not refused.
        Assert.Equal((DeliveryOfferState.Refused, "mailbox-damaged"), (fresh.State, fresh.Code));
        Assert.Equal("mailbox-damaged", Offer(rig, keep: false).Code);
        Assert.False(rig.Lane.Uncertain);
        Assert.Equal(lines, rig.Lines.Count);
        Assert.Empty(rig.Journal.PendingRecords(S));
        Assert.Empty(typed);
        Assert.NotEqual(DeliveryOfferState.Refused, Offer(rig, "owner words", owner: true).State);
    }

    // #6415: on positive end proof unread mail, owner words included, drops as target-ended with that sender outcome; nothing is typed anywhere.
    [Fact]
    public async Task An_ended_target_drops_its_unread_mail_as_target_ended_and_never_types_it()
    {
        var rig = Open();
        var mail = Guid.NewGuid();
        (_, _) = (Offer(rig, id: mail), Offer(rig, "owner words", owner: true));
        failure = "targetEnded";
        Assert.Contains(S, rig.Lane.PendingTargets());
        Assert.True(rig.Lane.HasPending(S)); // the pump's own gate, with no reader proof needed
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.All(rig.Journal.Mailbox(S), e => Assert.Equal(("dropped", "target-ended"), (e.State, e.Reason)));
        Assert.Equal("targetEnded", rig.Journal.MailboxOutcome(mail, S, new("peer"))!.Outcome);
        Assert.Empty(composer.Typed); Assert.Empty(typed);
        Assert.False(rig.Lane.HasPending(S));
        Assert.DoesNotContain(S, rig.Lane.PendingTargets());
    }

    [Fact]
    public async Task Filed_mail_rings_once_after_a_restart_but_never_past_its_ttl()
    {
        var before = Open();
        (_, _) = (Offer(before, priority: "fyi"), Offer(before, owner: true));
        time.Advance(TimeSpan.FromMinutes(61));
        var rig = Open(from: before);
        Assert.Contains(S, rig.Lane.PendingTargets());
        recoverable = false; // #5968: recovered mail whose authority is unknown holds
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        (recoverable, onRing) = (true, () => doors.Close(target));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        doors.Advertise(target); onRing = null;
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(Doorbell.Format(new(0, 1, 2, 2, S)), Assert.Single(composer.Typed));
        Assert.Equal("ttl", rig.Journal.Mailbox(S)[0].Reason);
        Assert.True(rig.Ringer.Sighted(target, composer.Typed[0], ++position));
        revoked = true; // revoked mail is dropped as the typed route drops it, never announced
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal("revoked", rig.Journal.Mailbox(S)[1].Reason);
        Assert.Single(composer.Typed);
    }

    // #6417: one message whose authority is unknown after a restart (its payload cannot be loaded) is held alone and the doorbell
    // still rings for the rest; with no known message current there is nothing to announce.
    [Theory, InlineData(false), InlineData(true)]
    public async Task One_unverifiable_message_is_held_alone_and_rings_only_when_a_known_message_is_current(bool blocked)
    {
        var before = Open();
        var (bad, good) = (Guid.NewGuid(), Guid.NewGuid());
        (_, _) = (Offer(before, id: bad), Offer(before, id: good));
        var rig = Open(from: before);
        (current, _) = (!blocked, unknown.Add(bad));
        Assert.Equal(blocked ? LaneResult.Waiting : LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(blocked ? 0 : 1, composer.Typed.Count);
        Assert.All(rig.Journal.Mailbox(S), e => Assert.Equal("mailboxed", e.State));
    }

    // #6417: a known message whose own authority is not current is held alone too, and the rest still rings; stale or unknown
    // authority never counts as allowed, so with nothing else current there is no ring.
    [Theory, InlineData(true), InlineData(false)]
    public async Task A_message_whose_own_authority_is_not_current_is_held_alone_and_the_rest_rings(bool rings)
    {
        var before = Open();
        var (bad, good) = (Guid.NewGuid(), Guid.NewGuid());
        (_, _) = (Offer(before, id: bad), Offer(before, id: good));
        var rig = Open(from: before);
        stale.Add(bad);
        if (!rings) { unknown.Add(good); }
        Assert.Equal(rings ? LaneResult.HandedOff : LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(rings ? 1 : 0, composer.Typed.Count);
        Assert.All(rig.Journal.Mailbox(S), e => Assert.Equal("mailboxed", e.State));
    }

    // #6813: on that mixed fixture the pointer counts and ranges only the message a read shows, the read that follows shows
    // it and counts the held one, and a held message newer than the settled ring does not re-ring it before the backoff.
    [Theory, InlineData(true), InlineData(false)]
    public async Task The_doorbell_counts_only_what_the_following_read_shows(bool heldFirst)
    {
        var before = Open();
        var (bad, good) = (Guid.NewGuid(), Guid.NewGuid());
        if (heldFirst) { (_, _) = (Offer(before, "held words", id: bad), Offer(before, "shown words", id: good)); }
        else { (_, _) = (Offer(before, "shown words", id: good), Offer(before, "held words", id: bad)); }
        var rig = Open(from: before);
        stale.Add(bad);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        var m = heldFirst ? 2 : 1;
        Assert.Equal(Doorbell.Format(new(0, 1, m, m, S)), Assert.Single(composer.Typed));
        var at = new DateTimeOffset(target.StartedAt, TimeSpan.Zero);
        var reader = new MailboxReader(rig.Store, rig.Journal, id => rig.Blobs.GetValueOrDefault(id),
            i => rig.Mail!.Readable(i.Request, () => current && !stale.Contains(i.Request)), () => [new(S, new(42, at), "account")], _ => { });
        var page = reader.Read(S, new AgentBridge.Local.ProcessAncestry([new(900, at, "pwsh.exe"), new(42, at, "node.exe")], true), $"m{m}").Text!;
        Assert.Contains("shown words", page);
        Assert.DoesNotContain("held words", page);
        Assert.Equal(heldFirst, page.Contains("[ab:held=1|authority=1]", StringComparison.Ordinal));
        Assert.True(rig.Ringer.Sighted(target, composer.Typed[0], ++position));
        Assert.Equal(time.GetUtcNow().AddMinutes(10), rig.Mail!.WakeAt(S));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Single(composer.Typed);
    }

    LaneComposition PersonLane(Rig rig) => new(() => new() { LaneDelivery = true }, () => true, rig.Gate, new NoReplies(),
        new((_, _) => Task.FromResult(box), time), folder, _ => { }, time, () => rig.Journal,
        () => new DeliveryJournal(new byte[32], _ => { }, _ => { })) { OpenMailbox = (_, _) => rig.Mail };

    sealed class Writable : IAgentHaBridgeProbe { public string? Active() => null; }

    Guid FileMail(Rig rig, LaneComposition lane, NoSessions sessions, string senderClass, Func<AgentMessagingSettings> settings)
    {
        var id = Guid.NewGuid();
        var sender = new DeliverySender(senderClass, Owner: senderClass == "owner");
        var item = new DeliveryQueueItem(id, S, S, sender, senderClass + " private words", "account",
            sessions.ProcessOf(S)!, time.GetUtcNow()) { Owner = sender.Owner ? new(sender.Id, Local: true) : null };
        var targetFence = LiteComposition.TargetFence(new LiteLaunchLog(sessions.ProcessOf), settings, () => true, () => true);
        var replies = new NoReplies();
        var fence = sender.Owner
            ? new OwnerReplyQueue(lane, sessions, replies, replies, () => "account", _ => true, () => null, _ => null).Recovery(item)
            : LiteComposition.RecoveryFence(sessions, targetFence, () => "account")(item);
        rig.Mail!.Remember(id, fence.Current, fence.Revoked);
        Assert.Equal(MailboxAdmission.Queued, rig.Store.Accept(item, senderClass, "normal"));
        return id;
    }

    Guid FilePersonReply(LaneComposition lane, NoSessions sessions)
    {
        var id = Guid.NewGuid();
        var person = new PersonReplyMailbox(lane, sessions, () => "account", new Writable(), time);
        var reply = person.Offer(new() { Id = S, Request = id.ToString("D"), Text = "person words",
            IntentSource = () => ReplyIntent.Steer }, "phone", out _);
        Assert.Equal(ReplyStage.Mailboxed, reply?.Stage);
        return id;
    }

    [Fact]
    public async Task A_person_reply_ring_never_exposes_held_agent_or_system_mail_to_the_reader()
    {
        var rig = Open();
        var sessions = new NoSessions(new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)));
        using var lane = PersonLane(rig);
        var settings = AgentMessagingSettings.Default;
        var held = new[] { "agent", "system" }.Select(c => FileMail(rig, lane, sessions, c, () => settings)).ToArray();
        settings = settings with { Remote = AgentMessagingSettings.Off };
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Empty(composer.Typed);
        var person = FilePersonReply(lane, sessions);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Single(composer.Typed);
        Assert.All(rig.Journal.Mailbox(S), e => Assert.Equal("mailboxed", e.State));
        var reader = new MailboxReader(rig.Store, rig.Journal, id => rig.Blobs.GetValueOrDefault(id),
            item => rig.Mail!.Readable(item.Request, () => false), () => [new(S, sessions.ProcessOf(S)!, "account")], _ => { }, time);
        var caller = new ProcessAncestry([new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero), "node.exe")], true);
        var page = reader.Read(S, caller);
        Assert.Null(page.Refused);
        Assert.Contains("person words", page.Text!);
        Assert.Contains("[ab:section=owner]", page.Text!);
        Assert.Contains("[ab:held=2|authority=2]", page.Text!);
        foreach (var c in new[] { "agent", "system" })
        {
            Assert.DoesNotContain(c + " private words", page.Text!);
            Assert.DoesNotContain("[ab:section=" + c + "]", page.Text!);
        }
        Assert.All(held, id => Assert.DoesNotContain(id.ToString("D"), page.Text!));
        Assert.False(page.More);
        Assert.Null(reader.Commit(S, caller, page.Page!).Refused);
        Assert.Equal("read", rig.Journal.Mailbox(S).Single(e => e.Id == person).State);
        Assert.All(rig.Journal.Mailbox(S).Where(e => held.Contains(e.Id)), e => Assert.Equal("mailboxed", e.State));
        Assert.Empty(typed);
    }

    [Theory, InlineData("agent", false), InlineData("system", false), InlineData("owner", true), InlineData("person", true)]
    public async Task The_kill_switch_holds_agent_and_system_rings_but_not_owner_or_person_words(string senderClass, bool rings)
    {
        var rig = Open();
        var sessions = new NoSessions(new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)));
        using var lane = PersonLane(rig);
        var settings = AgentMessagingSettings.Default;
        if (senderClass == "person") { FilePersonReply(lane, sessions); }
        else { FileMail(rig, lane, sessions, senderClass, () => settings); }
        Assert.True(rig.Mail!.Authorized(S));
        settings = settings with { Remote = AgentMessagingSettings.Off };
        Assert.Equal(rings ? LaneResult.HandedOff : LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(rings ? 1 : 0, composer.Typed.Count);
        Assert.Equal(rings ? 1 : 0, rig.Journal.Rings(S).Length);
        Assert.Equal("mailboxed", Assert.Single(rig.Journal.Mailbox(S)).State);
        Assert.Empty(typed);
    }

    // #5966: a message whose sender is revoked between its parts is dropped with the rest of the batch, and the doorbell
    // still rings this round for the mail left.
    [Fact]
    public async Task Revoked_mail_mid_parts_drops_with_the_batch_and_the_rest_still_rings()
    {
        var before = Open();
        var (big, other) = (Guid.NewGuid(), Guid.NewGuid());
        (_, _, _) = (Offer(before, id: big), Offer(before, id: other), Offer(before, owner: true));
        Assert.Single(before.Store.Hold(S, "p1", [big]));
        before.Store.Commit(S, [new(big, "parts", Ends: [5, 13])]);
        before.Store.Release(S, "p1");
        before.Store.Commit(S, [new(big, "read-part", Part: 1, End: 5)]);
        var rig = Open(from: before);
        gone.UnionWith([big, other]);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(["revoked", "revoked", null], rig.Journal.Mailbox(S).Select(e => e.Reason));
        Assert.Equal("mailboxed", rig.Journal.Mailbox(S)[2].State);
        Assert.Single(composer.Typed);
    }

    [Fact]
    public void Filed_mail_is_not_bounded_by_the_visible_composer_even_if_the_proof_is_lost_mid_offer_but_typed_mail_still_is()
    {
        var rig = Open();
        var reads = 0;
        onMode = () => { if (++reads == 2) { doors.Close(target); } };
        Assert.Equal(DeliveryOfferState.Queued, Offer(rig, budget: t => t.Length <= 8).State);
        Assert.Empty(rig.Journal.PendingRecords(S));
        Assert.Equal("tooLargeToVerify", Offer(rig, budget: t => t.Length <= 8).Code);
    }

    [Fact]
    public async Task An_unsettled_doorbell_fences_typed_handoffs_and_no_doorbell_is_typed_past_an_uncertain_worker()
    {
        var rig = Open();
        rig.Gate.MarkWorkerUncertain(new TaskCompletionSource().Task);
        Offer(rig);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Empty(composer.Typed);
        rig = Open(sub: "b");
        Offer(rig);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        doors.Close(target);
        Assert.Equal(DeliveryOfferState.Pending, Offer(rig).State);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Empty(typed);
        Assert.True(rig.Ringer.Sighted(target, composer.Typed[0], ++position));
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Single(typed);
    }

    // #5968 P1: the Enter fence never asks for an empty composer (its own pasted line is there); a refused Enter parks visibly.
    [Fact]
    public async Task A_refused_enter_parks_the_doorbell_visibly_and_keeps_its_target_observed_without_typing_again()
    {
        var rig = Open();
        Offer(rig);
        composer.RefuseEnter = true;
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        var keyed = time.GetUtcNow();
        time.Advance(TimeSpan.FromSeconds(5));
        Parked(rig);
        Assert.Equal(keyed, rig.Lane.ReadDeferral(S)!.Since);
        Assert.True(rig.Lane.HasPending(S));
        Assert.Contains(S, rig.Lane.PendingTargets());
        (composer.RefuseEnter, composer.Holding) = (false, false);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Single(composer.Typed);
        Assert.True(rig.Ringer.Sighted(target, composer.Typed[0], ++position));
        Assert.Null(rig.Lane.ReadDeferral(S));
    }

    [Fact]
    public async Task A_doorbell_takes_the_shared_claim_and_typing_slot_so_no_reply_interleaves_with_it()
    {
        var rig = Open();
        Offer(rig);
        var reply = Guid.NewGuid();
        Assert.True(rig.Gate.TryClaim(S, reply));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        rig.Gate.Release(S, reply);
        await rig.Gate.WaitToTypeAsync();
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        rig.Gate.DoneTyping();
        Assert.Empty(composer.Typed);
        Assert.Empty(rig.Journal.Rings(S));
        Assert.True(rig.Lane.HasPending(S));
        composer.OnType = () => Assert.False(rig.Gate.TryClaim(S, reply));
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.True(rig.Gate.TryClaim(S, reply));
    }

    [Fact]
    public async Task A_failed_revoked_drop_before_the_ring_latches_the_shared_gate()
    {
        var before = Open();
        Offer(before);
        var rig = Open(from: before);
        (revoked, failAppend) = (true, true);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.True(rig.Lane.Uncertain);
        Assert.Null(rig.Gate.TryExclude(TimeSpan.FromSeconds(30), out var why));
        Assert.Equal(DeliveryGate.Blocker.JournalUncertain, why);
        Assert.Empty(composer.Typed);
    }

    // #5968: parked visibility follows the pending ring itself: one recovered after a restart (its keys unknown) stays parked and
    // observed, and a retired parked ring's state never attaches to its replacement.
    [Fact]
    public async Task Parked_visibility_follows_the_ring_across_a_restart_and_never_attaches_to_its_replacement()
    {
        var before = Open();
        Offer(before);
        composer.RefuseEnter = true;
        Assert.Equal(LaneResult.Waiting, await before.Lane.DeliverNextAsync(S));
        var rig = Open(from: before);
        Parked(rig);
        Assert.True(rig.Lane.HasPending(S));
        Assert.Contains(S, rig.Lane.PendingTargets());
        (composer.RefuseEnter, composer.Holding) = (false, false);
        time.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal("lane-clear", rig.Ringer.Check(target, new(false, true, true, true, rig.Journal.Rings(S)[^1].At)));
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(2, composer.Typed.Count);
        Assert.Null(rig.Lane.ReadDeferral(S));
        Assert.False(rig.Lane.HasPending(S));
    }

    [Fact]
    public async Task A_composer_that_throws_after_the_ring_record_leaves_the_ring_parked_and_observed()
    {
        var rig = Open();
        Offer(rig);
        composer.OnType = () => throw new InvalidOperationException("composer");
        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Lane.DeliverNextAsync(S));
        Parked(rig);
        Assert.Contains(S, rig.Lane.PendingTargets());
        composer.OnType = null;
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Empty(composer.Typed);
    }

    // #5968 P1: the composer's Submitted is not proof the CLI took the line. Unsighted past the window, the ring parks,
    // typed work behind it says why, and the sender's receipt says the mail waits on a parked doorbell.
    [Fact]
    public async Task A_submitted_doorbell_never_sighted_parks_after_the_proof_window_for_typed_work_and_mail_receipts()
    {
        var rig = Open();
        var id = Guid.NewGuid();
        Offer(rig, id: id);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.False(rig.Lane.HasPending(S));
        Assert.Equal("Mailbox: queued.", rig.Lane.Query(id, S, new("peer")).Reason);
        doors.Close(target);
        Assert.Equal(DeliveryOfferState.Pending, Offer(rig).State);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        time.Advance(TimeSpan.FromSeconds(10));
        Parked(rig);
        Assert.Contains(S, rig.Lane.PendingTargets());
        Assert.Equal("Mailbox: queued; doorbell parked.", rig.Lane.Query(id, S, new("peer")).Reason);
        Assert.True(rig.Ringer.Sighted(target, composer.Typed[0], ++position));
        Assert.Equal("Mailbox: queued.", rig.Lane.Query(id, S, new("peer")).Reason);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        Assert.Single(typed);
    }

    // #9085 S3d: an unproven incarnation that refuses input (it runs as administrator) is held, but never probed or recovered, and
    // its hold is not logged or flagged stuck as reader-unproven: no probe could reach it. Once input is accepted it is probed.
    [Fact]
    public async Task An_unproven_target_refusing_input_is_never_probed_or_flagged_reader_unproven()
    {
        doors.Close(target); bound = _ => target;
        var rig = Open();
        refusal = "the session runs as administrator";
        Assert.Equal(DeliveryOfferState.Pending, Offer(rig).State);
        Assert.False(rig.Lane.HasPending(S));
        Assert.Null(rig.Lane.WakeAt(S));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        time.Advance(DeliveryLaneScheduler.StuckAfter + DeliveryLaneScheduler.Reprobe);
        Assert.False(rig.Lane.HasPending(S));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Empty(composer.Typed); Assert.Empty(typed);
        Assert.DoesNotContain(logged, l => l.Contains("reader-unproven", StringComparison.Ordinal));
        Assert.Empty(flags); Assert.Null(rig.Lane.ReadStuck(S));

        refusal = null; box = (true, true);
        Assert.True(rig.Lane.HasPending(S));
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S)); // the probe
        Assert.Single(composer.Typed);
        var keyed = (composer.Prefixed, composer.Reentered, composer.Wiped);
        // A probe left in the box past its window is not recovered once input is refused.
        (box, refusal) = ((true, false), "the session runs as administrator");
        time.Advance(DeliveryLaneScheduler.ProbeWindow);
        Assert.False(rig.Lane.HasPending(S));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(keyed, (composer.Prefixed, composer.Reentered, composer.Wiped));
        Assert.Single(composer.Typed); Assert.Empty(typed);
    }

    // #9085 S3d-2: once its own `inbox wait` proves the reader (no read), a session refusing input has its held mail filed, so the
    // unread line can wake it; still nothing is typed into it and no ring is recorded.
    [AgentBridge.Transport.Tests.WindowsFact("the payload store protects each held body with DPAPI")]
    public async Task Held_mail_of_a_target_refusing_input_is_filed_once_its_reader_is_proven_with_nothing_typed()
    {
        var queues = Path.Combine(folder, "queue");
        Directory.CreateDirectory(queues);
        doors.Close(target); bound = _ => target;
        var rig = Open(queue: new DeliveryQueueStore(queues));
        refusal = "the session runs as administrator";
        Assert.Equal(DeliveryOfferState.Queued, Offer(rig).State);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Empty(rig.Journal.Mailbox(S)); // held in the lane: unproven, and no probe may be typed into it
        Assert.False(rig.Lane.HasPending(S));
        doors.Advertise(target); // its own `inbox wait` proved the reader
        Assert.True(rig.Lane.HasPending(S));
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Assert.Equal(["mailboxed"], rig.Journal.Mailbox(S).Select(e => e.State));
        Assert.False(rig.Lane.HasPending(S));
        Assert.Empty(composer.Typed); Assert.Empty(typed); Assert.Empty(rig.Journal.Rings(S));
    }

    // Audit item 6: typed work behind a ringing doorbell never gets a readiness verdict, so once the ring parks its overdue status
    // must name the park; before, it read "accepted" with no deferral for as long as the ring stayed parked.
    [Fact]
    public async Task Typed_work_overdue_behind_a_parked_doorbell_names_lane_parked_since_the_ring_parked()
    {
        var rig = Open();
        Offer(rig);
        Assert.Equal(LaneResult.HandedOff, await rig.Lane.DeliverNextAsync(S));
        doors.Close(target);
        var id = Guid.NewGuid();
        Offer(rig, id: id);
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        // Its proof window closed at +10 s; nothing looks until +31 s, and the status still names when it parked.
        var parkedAt = time.GetUtcNow().AddSeconds(10);
        time.Advance(TimeSpan.FromSeconds(31));
        var status = rig.Lane.Query(id, S, new("peer"));
        Assert.True(status.Overdue);
        Assert.Equal(new DeliveryDeferral("lane-parked", parkedAt), status.Deferral);
        Parked(rig);
        Assert.Equal(parkedAt, rig.Lane.ReadDeferral(S)!.Since);
        Assert.Empty(typed);
    }

    // #5968 P1: a doorbell runs outside delivery admission, so a prepared stop must fence its keys and its own-prefix Enter.
    [Fact]
    public async Task A_prepared_stop_types_no_doorbell_and_presses_no_own_prefix_enter_until_its_lease_ends()
    {
        var fresh = Open(sub: "b");
        Offer(fresh);
        using (var lease = await fresh.Gate.PrepareStopAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.NotNull(lease);
            Assert.Equal("composer-busy", fresh.Ringer.Ring(target, ++position));
        }
        Assert.Empty(composer.Typed);
        var rig = Open();
        Offer(rig);
        composer.Foreign = "someone's draft";
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        Parked(rig);
        composer.Foreign = null;
        using (var lease = await rig.Gate.PrepareStopAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.NotNull(lease);
            Assert.Equal("doorbell-parked", rig.Ringer.Check(target, new(false, true, false, false, time.GetUtcNow())));
            Assert.Equal(0, composer.Prefixed);
        }
        Assert.Equal("doorbell-parked", rig.Ringer.Check(target, new(false, true, false, false, time.GetUtcNow())));
        Assert.Equal(1, composer.Prefixed);
    }

    // #5979 P1: a failed injector's worker may still be sending keys once it lets go of the typing slot, so the doorbell's own-prefix
    // Enter waits until that worker is proven gone, and never runs while the shared gate's journal is uncertain.
    [Fact]
    public async Task No_own_prefix_enter_is_pressed_while_a_failed_injector_worker_may_still_type_or_the_journal_is_uncertain()
    {
        var rig = Open();
        Offer(rig);
        composer.Foreign = "someone's draft";
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        composer.Foreign = null;
        var worker = new TaskCompletionSource();
        rig.Gate.MarkWorkerUncertain(worker.Task);
        Assert.Equal("doorbell-parked", rig.Ringer.Check(target, new(false, true, false, false, time.GetUtcNow())));
        Assert.Equal(0, composer.Prefixed);
        worker.SetResult();
        Assert.Equal("doorbell-parked", rig.Ringer.Check(target, new(false, true, false, false, time.GetUtcNow())));
        Assert.Equal(1, composer.Prefixed);
        rig.Gate.MarkJournalUncertain();
        Assert.Equal("doorbell-parked", rig.Ringer.Check(target, new(false, true, false, false, time.GetUtcNow())));
        Assert.Equal(1, composer.Prefixed);
    }

    // #5979: the Enter fence itself, failing after the doorbell's own paste, refuses Enter and parks the ring.
    [Theory]
    [InlineData("cancelled")]
    [InlineData("worker")]
    [InlineData("target")]
    [InlineData("journal")]
    public async Task A_fence_that_fails_after_the_doorbells_own_paste_refuses_enter_and_parks_the_ring(string cause)
    {
        var rig = Open();
        Offer(rig);
        using var cancel = new CancellationTokenSource();
        composer.OnPaste = () =>
        {
            if (cause == "cancelled") { cancel.Cancel(); }
            else if (cause == "worker") { rig.Gate.MarkWorkerUncertain(new TaskCompletionSource().Task); }
            else if (cause == "journal") { rig.Gate.MarkJournalUncertain(); } // another lane's journal (the priority journal) failed
            else { failure = "target-ended"; }
        };
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S, cancel.Token));
        Assert.Single(composer.Typed);
        Assert.True(composer.Holding);
        failure = null;
        Parked(rig);
        Assert.Contains(S, rig.Lane.PendingTargets());
    }

    // #5979 P1: a person's ring has no scheduler fence, so the ringer itself refuses Enter on shared journal doubt after its paste,
    // and a ring flush that fails latches the shared gate before the ringer lets go of it.
    [Fact]
    public void A_manual_ring_refuses_enter_on_shared_journal_doubt_and_a_failed_ring_flush_latches_the_gate()
    {
        var rig = Open();
        Offer(rig);
        composer.OnPaste = rig.Gate.MarkJournalUncertain;
        Assert.Equal("doorbell-parked", rig.Ringer.Ring(target, ++position, manual: () => new HashSet<Guid>()));
        (composer.OnPaste, composer.Holding) = (null, false);
        rig = Open(sub: "b");
        Offer(rig);
        failAppend = true;
        Assert.Throws<IOException>(() => rig.Ringer.Ring(target, ++position, manual: () => new HashSet<Guid>()));
        Assert.Null(rig.Gate.TryExclude(TimeSpan.FromSeconds(30), out var why));
        Assert.Equal(DeliveryGate.Blocker.JournalUncertain, why);
    }

    // #5984 D1: doubt latched while the lane's own fence reads is still seen, since the ringer checks soundness after that fence,
    // right before the key: no paste, or no Enter with the ring parked.
    [Theory, InlineData(true), InlineData(false)]
    public async Task Doubt_raised_inside_the_lanes_own_fence_refuses_the_paste_or_enter_it_guards(bool paste)
    {
        var rig = Open();
        Offer(rig);
        Action raise = () => onAdapter = rig.Gate.MarkJournalUncertain;
        if (paste) { composer.OnType = raise; } else { composer.OnPaste = raise; }
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        onAdapter = null;
        if (paste) { Assert.Empty(composer.Typed); Assert.Equal("not-typed", Assert.Single(rig.Journal.Rings(S)).Reason); return; }
        Assert.True(composer.Holding);
        Parked(rig);
    }

    // #5984 D2: the own-prefix Enter takes the same last check after its fresh proof read, so doubt raised during that read refuses
    // it and the ring stays parked with its one retry.
    [Theory, InlineData(true), InlineData(false)]
    public async Task Doubt_raised_during_the_own_prefix_proof_refuses_its_enter(bool doubt)
    {
        var rig = Open();
        Offer(rig);
        composer.Foreign = "someone's draft";
        Assert.Equal(LaneResult.Waiting, await rig.Lane.DeliverNextAsync(S));
        (composer.Foreign, composer.Proof) = (null, true);
        if (doubt) { composer.OnProof = rig.Gate.MarkJournalUncertain; }
        Assert.Equal("doorbell-parked", rig.Ringer.Check(target, new(false, true, false, false, time.GetUtcNow())));
        Assert.Equal((1, doubt ? 0 : 1), (composer.Prefixed, composer.Entered));
        Assert.Equal(doubt, rig.Ringer.ParkedRing(S) is not null);
    }

    // #6192: a read page's fence stays while it can be replayed, and goes once its payload is trimmed; a failed trim keeps it.
    [Theory, InlineData(false), InlineData(true)]
    public void A_read_pages_fence_goes_once_its_payload_is_trimmed_and_stays_when_the_trim_fails(bool fails)
    {
        var rig = Open(); var id = Guid.NewGuid(); Assert.Equal(DeliveryOfferState.Queued, Offer(rig, id: id).State);
        rig.Store.Commit(S, [new(id, "read")]); (current, failRemove) = (false, fails);
        rig.Mail!.Authorized(S); Assert.False(rig.Mail.Readable(id, () => true)); // judged for its fence pruning; no unread mail rings nothing (#6417)
        time.Advance(TimeSpan.FromDays(8)); rig.Store.Trim();
        rig.Mail.Authorized(S); Assert.Equal(!fails, rig.Mail.Readable(id, () => true));
    }

    // #6192: an offer's retained revocation latch is probed by concurrent reads; a stalled read that saw none never clears what another saw.
    [Fact]
    public void A_revocation_one_read_saw_stays_latched_when_a_racing_read_that_saw_none_finishes_last()
    {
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
        Assert.Equal(DeliveryOfferState.Queued, rig.Lane.Offer(id, S, sender, "private words", () => true, Probe, durable: item).State);
        Exception? failed = null;
        var reader = new Thread(() => { try { rig.Mail!.Readable(id, () => true); } catch (Exception e) { failed = e; } });
        stalled = reader.ManagedThreadId; reader.Start();
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            Volatile.Write(ref revoked, true);
            Assert.False(rig.Mail!.Readable(id, () => true));
            Volatile.Write(ref revoked, false);
        }
        finally { release.Set(); Assert.True(reader.Join(TimeSpan.FromSeconds(10))); }
        Assert.Null(failed);
        Assert.False(rig.Mail.Readable(id, () => true));
    }

    // #6350 review: a read probes revocation before currency, so a revocation seen while the fence is not current stays latched.
    [Fact]
    public void A_read_page_revoked_while_not_current_stays_unreadable_once_both_recover()
    {
        var rig = Open(); var id = Guid.NewGuid(); var sender = new DeliverySender("peer", Owner: false);
        var item = new DeliveryQueueItem(id, S, S, sender, "private words", "account", new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, rig.Lane.Offer(id, S, sender, "private words", () => current, () => revoked, durable: item).State);
        rig.Store.Commit(S, [new(id, "read")]); (current, revoked) = (false, true);
        Assert.False(rig.Mail!.Readable(id, () => true));
        (current, revoked) = (true, false);
        Assert.False(rig.Mail.Readable(id, () => true));
    }
}
