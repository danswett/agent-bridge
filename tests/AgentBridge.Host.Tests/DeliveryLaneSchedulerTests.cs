using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    static readonly DeliverySender Person = new("person", Owner: true);
    static readonly GrantAudience Receiver = new(new string('a', 32), "profile");

    sealed class Fake : IDisposable
    {
        public readonly FakeTimeProvider Clock = new();
        public readonly List<byte[]> Disk = [];
        public readonly List<string> Logs = [];
        public readonly List<(string Session, string Text)> Flags = [];
        public readonly List<(string Id, string Reason)> Notices = [];
        public readonly List<(string Id, DeliveryNoticeCause Cause)> Causes = [];
        public readonly List<DeliveryHeader> Sent = [];
        public readonly List<string> Frames = [];
        public readonly DeliveryGate Gate;
        public readonly DeliveryJournal Journal;
        public readonly DeliveryLaneScheduler Scheduler;
        public (bool? Idle, bool? Empty) Screen = (true, true);
        public Func<Task> Sending = () => Task.CompletedTask;
        public Action? Noticing;
        public bool FailWrite;
        public Action? Writing;
        public Action? BeforeLimit;
        public int FailWriteAt = -1;
        public int? FailAtWrite;
        public int Dispatches;
        public int ComposerBudget = 16 * 1024;
        public Func<string, bool>? ComposerFit;
        public string? LastFrame, LastSummary;
        public Func<bool>? StillCurrent;
        public bool Active = true;
        public DeliverySender? LastSender;
        public bool LastRequireIdle;
        public AgentKind Adapter = AgentKind.Copilot;
        public ReplyResult DispatchResult = new(AnswerOutcome.Delivered);
        public string? Refusal;
        public Fake(IEnumerable<DeliveryJournalRecord>? reservations = null, bool dispatch = false,
            IPriorityAnchor? anchor = null, DeliveryQueueStore? store = null, bool batch = false,
            Func<string, string?>? targetFailure = null, IDictionary<(string, string), DeliveryJournalRecord>? latest = null)
        {
            Gate = new(Clock);
            Journal = new(new byte[32], b =>
            {
                Writing?.Invoke();
                if (FailWrite || Disk.Count == FailWriteAt || Disk.Count == FailAtWrite) { throw new IOException("full"); }
                Disk.Add(b);
            }, Logs.Add, reservations, anchor, latest) { ReceivingAccount = () => Person.Id };
            Scheduler = new(Journal, Gate, _ => Screen, async (_, header, _) =>
            {
                Assert.Equal(DeliveryState.Handoff, Journal.State("target", header.Id) ??
                    Journal.State("other", header.Id));
                await Sending();
                Sent.Add(header);
            }, n => { Assert.Equal("system", n.From); Notices.Add((n.Item.Id, n.Reason)); Causes.Add((n.Item.Id, n.Cause)); Noticing?.Invoke(); }, Clock)
            {
                BatchDispatch = batch,
                Log = Logs.Add,
                Flag = (session, text) => Flags.Add((session, text)),
                Adapter = _ => Adapter,
                QueueStore = store,
                TargetFailure = targetFailure,
                TargetRefusal = _ => Refusal,
                Dispatch = dispatch ? async (request, cancellation) =>
                {
                    var attempt = Guid.Parse(request.Request);
                    Assert.True(Gate.TryClaim(request.Id, attempt));
                    await Gate.WaitToTypeAsync(cancellation);
                    try
                    {
                        if (request.StillCurrent?.Invoke() != true) { return new(AnswerOutcome.Refused); }
                        BeforeLimit?.Invoke();
                        if (request.LimitHandoff?.Invoke(ComposerFit ?? (ComposerBudget > 0 ? t => System.Text.Encoding.UTF8.GetByteCount(t) <= ComposerBudget : null)) == false) { return new(AnswerOutcome.Refused); }
                        if (request.StillCurrent?.Invoke() != true) { return new(AnswerOutcome.Refused); }
                        LastSender = request.Sender; LastRequireIdle = request.RequireIdle;
                        var written = Disk.Count;
                        var frame = request.HandoffText!();
                        // As the replier: KeysGoing runs once before the first key, and a throw stops every key.
                        try { request.KeysGoing?.Invoke(); } catch (InvalidOperationException) { return new(AnswerOutcome.Unconfirmed); }
                        Frames.Add(frame);
                        Dispatches++; LastFrame = frame; LastSummary = request.HandoffSummary?.Invoke(); StillCurrent = request.StillCurrent;
                        // A person's reply and a Lite batch are typed as written; every other member carries a verified frame.
                        var handed = Records.Skip(written).Where(r => r.State == "handoff").Select(r => r.Header).ToArray();
                        var framed = DeliveryEnvelope.Parse(request.Id, frame, Journal.VerifyHandoff)
                            .Where(e => e.Header is not null).Select(e => e.Header!.Id).ToArray();
                        Assert.Equal(framed.Length == 0 && !frame.Contains("[ab:", StringComparison.Ordinal) ? [] :
                            handed.Where(h => !h.From.StartsWith("owner:", StringComparison.Ordinal)).Select(h => h.Id), framed);
                        Sent.AddRange(handed.Where(h => h.From.StartsWith("owner:", StringComparison.Ordinal) || framed.Contains(h.Id)));
                        await Sending();
                        return DispatchResult;
                    }
                    finally { Gate.DoneTyping(); Gate.Release(request.Id, attempt); }
                } : null,
            };
        }
        public bool Add(string id, DeliveryClass sender = DeliveryClass.Agent, string priority = "normal",
            string session = "target") => Scheduler.Enqueue(session,
                new(sender == DeliveryClass.System ? "system" : sender == DeliveryClass.Owner ? "owner:user" : "agent:user",
                    id, null, Clock.GetUtcNow(), priority, 0), "body " + id, sender);
        public Task<LaneResult> Next(string session = "target") => Scheduler.DeliverNextAsync(session);
        public async Task ObservingFor(TimeSpan remaining)
        {
            while (remaining > TimeSpan.Zero)
            {
                var step = remaining < TimeSpan.FromSeconds(2) ? remaining : TimeSpan.FromSeconds(2);
                Clock.Advance(step); remaining -= step;
                await Next();
            }
        }
        public PriorityCapability Grant(int hourly = 3)
        {
            var cap = new PriorityCapability(Guid.NewGuid(), "agent", new("person", Receiver.Device, "verified-person-proof",
                Clock.GetUtcNow(), new string('b', 64)), Receiver, Clock.GetUtcNow(), Clock.GetUtcNow().AddHours(2), hourly);
            Journal.IssuePriority(cap, Person, Receiver, () => true, Clock.GetUtcNow());
            return cap;
        }
        public DeliveryOfferStatus Urgent(Guid id, string? reason = "stop wrong work") => Scheduler.Offer(id, "target", new("agent"),
            "body", () => true, priority: new("urgent", reason), receiver: Receiver);
        public DeliveryJournalRecord[] Records => Disk.Select(b =>
            JsonSerializer.Deserialize<DeliveryJournalRecord>(b, ProtocolJson.Options)!).ToArray();
        public void Dispose() => Journal.Dispose();
    }

    [Theory]
    [InlineData("enqueue"), InlineData("handoff")]
    [InlineData("typed-uuid"), InlineData("typed-session")]
    [InlineData("unconfirmed-uuid"), InlineData("unconfirmed-session")]
    public void Invalid_pre_key_evidence_stays_unconfirmed_on_query_and_reoffer(string damage)
    {
        var request = Guid.NewGuid();
        var body = "body " + request;
        using var original = new Fake(dispatch: true, batch: true);
        Assert.True(original.Add(request.ToString()));
        var handoff = original.Journal.ReserveHandoff("target", Assert.Single(original.Journal.PendingRecords()).Header, body, 'q', marked: damage != "handoff");
        if (damage.StartsWith("typed", StringComparison.Ordinal) || damage.StartsWith("unconfirmed", StringComparison.Ordinal))
        { original.Journal.Write("target", handoff, body, damage.StartsWith("typed", StringComparison.Ordinal) ? DeliveryState.Typed : DeliveryState.Unconfirmed); }
        var records = original.Records.Select(r => damage == "enqueue" && r.State == "enqueued" ? r with { Hmac = "" } :
            damage == "handoff" && r.State == "handoff" ? r with { Reason = DeliveryJournal.KeysMarked } :
            damage == r.State + "-uuid" ? r with { Header = r.Header with { Id = Guid.NewGuid().ToString("D") } } :
            damage == r.State + "-session" ? r with { Session = "changed" } : r).ToArray();
        foreach (var history in new[] { records, records.Select(r => r with { ReplayHmac = null }).ToArray() })
        {
            using var restarted = new Fake(history, dispatch: true, batch: true);
            Assert.False(restarted.Journal.RecoverPending("target", request, body, out _));
            Assert.Equal(DeliveryOfferState.Unconfirmed, restarted.Scheduler.Query(request, "target", new("user")).State);
            Assert.True(restarted.Journal.Routed(request));
            Assert.Equal(DeliveryOfferState.Refused, restarted.Scheduler.Query(request, "unknown", new("user")).State);
            if (damage.EndsWith("-session", StringComparison.Ordinal))
            { Assert.Null(restarted.Scheduler.BoundTarget(request, new("user"))); }
            var retry = restarted.Scheduler.Offer(request, "target", new("user"), body, () => true);
            Assert.Equal(damage == "handoff" ? DeliveryOfferState.Refused : DeliveryOfferState.Unconfirmed, retry.State);
            Assert.Empty(restarted.Records);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ended_target_settlement_removes_only_flushed_items_from_both_lanes_even_if_a_later_append_fails(bool fail)
    {
        using var f = new Fake(dispatch: true, targetFailure: id => id == "target" ? "targetEnded" : null);
        var first = Guid.NewGuid(); var last = Guid.NewGuid(); var urgent = Guid.NewGuid(); var other = Guid.NewGuid();
        var agent = new DeliverySender("agent");
        f.Scheduler.Offer(first, "target", agent, "first", () => true);
        f.Scheduler.Offer(last, "target", agent, "last", () => true);
        f.Scheduler.Offer(urgent, "target", Person, "urgent", () => true);
        f.Scheduler.Offer(other, "other", agent, "other", () => true);
        if (fail)
        {
            f.FailAtWrite = f.Disk.Count + 2;
            await Assert.ThrowsAsync<IOException>(() => f.Next());
        }
        else { Assert.Equal(LaneResult.Waiting, await f.Next()); }
        Assert.Equal("targetEnded", f.Scheduler.Query(first, "target", agent).Code);
        Assert.Equal("targetEnded", f.Scheduler.Query(urgent, "target", Person).Code);
        Assert.Equal(fail ? DeliveryOfferState.Pending : DeliveryOfferState.Dropped, f.Scheduler.Query(last, "target", agent).State);
        Assert.Equal(fail ? new[] { last.ToString() } : [], f.Scheduler.ReadQueue("target").Messages.Select(m => m.Request));
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(other, "other", agent).State);
        var settled = fail ? new[] { first, urgent } : [first, last, urgent];
        Assert.Equal(settled.Select(id => id.ToString()).Order(), f.Causes.Select(n => n.Id).Order());
        Assert.All(f.Causes, n => Assert.Equal(DeliveryNoticeCause.TargetEnded, n.Cause));
        Assert.Equal(settled.Length, f.Records.Count(r => r.State == "dropped"));
        var writes = f.Disk.Count;
        f.Clock.Advance(TimeSpan.FromMinutes(10)); await f.Next();
        Assert.Equal(writes, f.Disk.Count); Assert.Empty(f.Sent); Assert.Equal(0, f.Dispatches);
    }

    [Fact]
    public void A_person_discards_one_queued_message_and_its_sender_reads_discarded()
    {
        using var f = new Fake(dispatch: true);
        var agent = new DeliverySender("agent");
        var kept = Guid.NewGuid(); var gone = Guid.NewGuid();
        f.Scheduler.Offer(kept, "target", agent, "kept", () => true);
        f.Scheduler.Offer(gone, "target", agent, "gone", () => true);
        Assert.Equal(QueueActionOutcome.Done, f.Scheduler.Discard("target", gone.ToString("D")).Outcome);
        Assert.Equal([kept.ToString()], f.Scheduler.ReadQueue("target").Messages.Select(m => m.Request));
        var status = f.Scheduler.Query(gone, "target", agent);
        Assert.Equal((DeliveryOfferState.Dropped, "discarded"), (status.State, status.Code));
        Assert.Equal((gone.ToString(), DeliveryNoticeCause.Discarded), Assert.Single(f.Causes));
        Assert.Equal("dropped", f.Records.Last().State);
        Assert.Equal(QueueActionOutcome.Gone, f.Scheduler.Discard("target", gone.ToString("D")).Outcome);
        Assert.Equal(QueueActionOutcome.Gone, f.Scheduler.Discard("other", kept.ToString("D")).Outcome);
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(kept, "target", agent).State);
    }

    [Fact]
    public async Task Deliver_now_moves_the_named_message_and_those_queued_before_it_but_not_later_arrivals()
    {
        using var f = new Fake(dispatch: true);
        var agent = new DeliverySender("agent");
        var a = Guid.NewGuid(); var b = Guid.NewGuid(); var c = Guid.NewGuid();
        f.Scheduler.Offer(a, "target", agent, "a", () => true);
        f.Scheduler.Offer(b, "target", agent, "b", () => true);
        f.Scheduler.Offer(c, "target", agent, "c", () => true);
        Assert.Equal(QueueActionOutcome.Done, f.Scheduler.Promote("target", b.ToString("D"), through: true).Outcome);
        Assert.Equal([("urgent", a.ToString()), ("urgent", b.ToString()), ("normal", c.ToString())],
            f.Scheduler.ReadQueue("target").Messages.Select(m => (m.Priority, m.Request)));
        Assert.Equal([a.ToString(), b.ToString()], f.Records.Where(r => r.State == "promoted").Select(r => r.Header.Id));
        Assert.All(f.Records.Where(r => r.State == "promoted"), r => Assert.Equal("delivered now by the person", r.Reason));
        Assert.Equal(QueueActionOutcome.Gone, f.Scheduler.Promote("target", Guid.NewGuid().ToString("D"), through: true).Outcome);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal([a.ToString(), b.ToString()], f.Sent.Take(2).Select(h => h.Id));
        Assert.Equal([c.ToString()], f.Scheduler.ReadQueue("target").Messages.Select(m => m.Request));
    }

    [Fact]
    public async Task A_person_promotes_a_queued_message_ahead_of_older_work_and_it_stays_urgent_after_restart()
    {
        using var original = new Fake(dispatch: true);
        var agent = new DeliverySender("agent");
        var older = Guid.NewGuid(); var promoted = Guid.NewGuid();
        original.Scheduler.Offer(older, "target", agent, "older", () => true);
        original.Scheduler.Offer(promoted, "target", agent, "promoted", () => true);
        Assert.Equal(QueueActionOutcome.Done, original.Scheduler.Promote("target", promoted.ToString("D")).Outcome);
        Assert.Equal(QueueActionOutcome.Done, original.Scheduler.Promote("target", promoted.ToString("D")).Outcome);
        Assert.Equal(QueueActionOutcome.Gone, original.Scheduler.Promote("other", older.ToString("D")).Outcome);
        Assert.Equal(("promoted", "urgent"), (original.Records.Last().State, original.Records.Last().Header.Priority));
        Assert.Equal(DeliveryOfferState.Pending, original.Scheduler.Query(promoted, "target", agent).State);
        using var f = new Fake(original.Records, dispatch: true);
        f.Scheduler.Restore([Saved(older, "older", agent), Saved(promoted, "promoted", agent)], _ => (() => true, () => false));
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal([promoted.ToString(), older.ToString()], f.Sent.Select(h => h.Id));
        Assert.DoesNotContain(f.Records, r => r.State == "demoted");
        original.Scheduler.Offer(Guid.NewGuid(), "target", agent, "newer", () => true);
        Assert.Equal(LaneResult.HandedOff, await original.Next());
        Assert.Equal(promoted.ToString(), original.Sent[0].Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Screen_deferrals_follow_the_shared_guard_on_both_scheduler_paths(bool dispatch)
    {
        using var f = new Fake(dispatch: dispatch) { Screen = (false, null) };
        void Add(string session)
        {
            if (dispatch) { f.Scheduler.Offer(Guid.NewGuid(), session, new("sender"), "private draft", () => true); }
            else { Assert.True(f.Add(Guid.NewGuid().ToString(), session: session)); }
        }
        Add("target");
        await f.Next();
        Assert.Equal("busy", f.Scheduler.ReadDeferral("target")!.Reason);
        f.Screen = (true, false); await f.Next();
        await f.ObservingFor(TimeSpan.FromMilliseconds(59999));
        Assert.Equal("composerNotEmpty", f.Scheduler.ReadDeferral("target")!.Reason);
        Add("other");
        await f.Next("other");
        Assert.Equal("composerNotEmpty", f.Scheduler.ReadDeferral("other")!.Reason);
        f.Clock.Advance(TimeSpan.FromMilliseconds(1)); await f.Next();
        Assert.Equal(60L, f.Scheduler.ReadDeferral("target")!.OldestAgeSeconds);
        f.Screen = (null, null); f.Clock.Advance(TimeSpan.FromMinutes(1)); await f.Next();
        Assert.Equal("other", f.Scheduler.ReadDeferral("target")!.Reason);
        Assert.False(f.Scheduler.ReadDeferral("target")!.DraftBlocked);
    }

    [Fact]
    public async Task An_unknown_or_changed_adapter_never_reserves_a_handoff()
    {
        using var f = new Fake(dispatch: true) { Adapter = AgentKind.Unknown };
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("sender"), "next turn", () => true);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        f.Adapter = AgentKind.Claude;
        await f.Gate.WaitToTypeAsync();
        var pending = f.Next();
        f.Adapter = AgentKind.Codex;
        f.Gate.DoneTyping();
        Assert.Equal(LaneResult.Waiting, await pending);
        Assert.Empty(f.Sent);
        Assert.DoesNotContain(f.Records, record => record.State == "handoff");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task A_reserved_handoff_keeps_authority_when_its_admission_snapshot_becomes_occupied_or_unknown(bool? empty)
    {
        using var f = new Fake(dispatch: true) { Adapter = AgentKind.Claude };
        f.Sending = () => { f.Screen = (empty.HasValue ? true : null, empty); Assert.True(f.StillCurrent!()); return Task.CompletedTask; };
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("sender"), "next turn", () => true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
    }

    [Fact]
    public async Task A_native_queued_receipt_never_claims_strict_after_turn_delivery_or_replays_the_handoff()
    {
        using var f = new Fake(dispatch: true) { DispatchResult = new(AnswerOutcome.Delivered) { Stage = ReplyStage.Queued } };
        var id = Guid.NewGuid(); var sender = new DeliverySender("sender");
        f.Scheduler.Offer(id, "target", sender, "next turn", () => true);
        Assert.Equal(LaneResult.Unconfirmed, await f.Next());
        Assert.Equal(DeliveryOfferState.Unconfirmed, f.Scheduler.Query(id, "target", sender).State);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Equal(1, f.Dispatches);
    }

    [Fact]
    public async Task A_lane_typed_lite_send_logs_one_terminal_line_per_request()
    {
        // #6258: the Offer's "accepted" line is not delivery; the lane logs the journal outcome once it types.
        using var f = new Fake(dispatch: true) { Screen = (false, true) };
        List<string> lines = []; f.Scheduler.Log = lines.Add;
        var id = Guid.NewGuid(); var sender = new DeliverySender("sender");
        f.Scheduler.Offer(id, "target", sender, "later", () => true);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.DoesNotContain(lines, l => l.Contains(id.ToString("D"), StringComparison.Ordinal));
        f.Screen = (true, true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(DeliveryOfferState.Delivered, f.Scheduler.Query(id, "target", sender).State);
        Assert.Equal([$"lane deliver: to target request {id:D}: delivered"], lines.Where(l => l.StartsWith("lane deliver:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_native_queued_lite_send_logs_unconfirmed_with_its_reason()
    {
        using var f = new Fake(dispatch: true) { DispatchResult = new(AnswerOutcome.Delivered) { Stage = ReplyStage.Queued, Reason = "queued in the agent" } };
        List<string> lines = []; f.Scheduler.Log = lines.Add;
        var id = Guid.NewGuid();
        f.Scheduler.Offer(id, "target", new("sender"), "next turn", () => true);
        Assert.Equal(LaneResult.Unconfirmed, await f.Next());
        Assert.Equal([$"lane deliver: to target request {id:D}: unconfirmed (queued in the agent)"],
            lines.Where(l => l.StartsWith("lane deliver:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Draft_blocking_starts_at_two_minutes_and_a_fresh_empty_screen_drains_in_order()
    {
        using var f = new Fake(dispatch: true) { Screen = (true, false) };
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", new("sender"), "first", () => true);
        var oldest = f.Clock.GetUtcNow();
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        f.Scheduler.Offer(second, "target", new("sender"), "second", () => true);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        var since = f.Clock.GetUtcNow();
        await f.ObservingFor(TimeSpan.FromMilliseconds(119999));
        Assert.False(f.Scheduler.ReadDeferral("target")!.DraftBlocked);
        f.Clock.Advance(TimeSpan.FromMilliseconds(1)); await f.Next();
        var state = f.Scheduler.ReadDeferral("target")!;
        Assert.Equal(("composerNotEmpty", since, oldest, 121L, true),
            (state.Reason, state.Since, state.OldestPendingAt, state.OldestAgeSeconds, state.DraftBlocked));
        Assert.Empty(f.Sent);
        f.Screen = (true, true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Null(f.Scheduler.ReadDeferral("target")?.LaneError); // #6335: the box read empty, so no draft warning remains
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(new[] { first.ToString(), second.ToString() }, f.Sent.Select(h => h.Id));
    }

    [Fact]
    public async Task Busy_readiness_and_a_new_queue_episode_reset_the_draft_clock()
    {
        using var f = new Fake(dispatch: true) { Screen = (true, false) };
        var revoked = false;
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("sender"), "first", () => true, () => revoked);
        await f.Next(); await f.ObservingFor(TimeSpan.FromMinutes(2));
        f.Screen = (false, false); await f.Next();
        Assert.Equal("busy", f.Scheduler.ReadDeferral("target")!.Reason);
        await f.ObservingFor(TimeSpan.FromMinutes(2));
        Assert.False(f.Scheduler.ReadDeferral("target")!.DraftBlocked);
        f.Screen = (null, null); await f.Next();
        await f.ObservingFor(TimeSpan.FromMinutes(2));
        Assert.False(f.Scheduler.ReadDeferral("target")!.DraftBlocked);
        f.Screen = (true, false); await f.Next();
        Assert.False(f.Scheduler.ReadDeferral("target")!.DraftBlocked);
        await f.ObservingFor(TimeSpan.FromMinutes(2)); revoked = true; await f.Next();
        Assert.Null(f.Scheduler.ReadDeferral("target"));
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("sender"), "second", () => true);
        await f.Next();
        Assert.False(f.Scheduler.ReadDeferral("target")!.DraftBlocked);
        f.Screen = (true, true); await f.Next();
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("sender"), "third", () => true);
        f.Screen = (true, false); await f.Next();
        Assert.False(f.Scheduler.ReadDeferral("target")!.DraftBlocked);
    }

    // Owner P0 (#6335): a busy turn whose box reads empty, or that hides the box ("Waiting for background agents"), is not a
    // draft. The lane says busy, never "lane-parked; clear the input box", and delivers once the box reads idle and empty.
    [Theory]
    [InlineData(false, true, false), InlineData(false, null, false), InlineData(null, null, false), InlineData(false, true, true)]
    [InlineData(false, null, true)]
    public async Task A_busy_or_unread_empty_box_is_never_reported_as_a_draft(bool? idle, bool? empty, bool textFirst)
    {
        using var f = new Fake(dispatch: true) { Screen = textFirst ? (false, false) : (idle, empty) };
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("sender"), "body", () => true);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        // Text seen in the busy box, then the same turn's box read empty inside the minute's refresh.
        if (textFirst) { Assert.Equal("composer-unverified", f.Scheduler.ReadDeferral("target")!.LaneError); f.Screen = (idle, empty); await f.ObservingFor(TimeSpan.FromSeconds(2)); }
        else { await f.ObservingFor(TimeSpan.FromMinutes(3)); }
        var state = f.Scheduler.ReadDeferral("target")!;
        Assert.Equal((idle == false ? "busy" : "other", (string?)null, false), (state.Reason, state.LaneError, state.DraftBlocked));
        f.Screen = (true, true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Single(f.Sent);
    }

    // #6335: a draft seen once, then a box read idle and empty that takes the next send, leaves no draft warning on the rest of the queue.
    [Fact]
    public async Task A_box_read_empty_and_ready_after_a_draft_clears_the_draft_warning_for_the_items_still_queued()
    {
        using var f = new Fake(dispatch: true) { Screen = (false, false) };
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("sender"), "a", () => true);
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("sender"), "b", () => true);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Equal("composer-unverified", f.Scheduler.ReadDeferral("target")!.LaneError);
        f.Screen = (true, true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Single(f.Sent);
        Assert.Null(f.Scheduler.ReadDeferral("target")?.LaneError);
    }

    [Fact]
    public async Task A_gap_in_observation_expires_the_snapshot_and_restarts_the_continuous_draft_clock()
    {
        using var f = new Fake(dispatch: true) { Screen = (true, false) };
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("sender"), "body", () => true);
        await f.Next(); await f.ObservingFor(TimeSpan.FromMinutes(2));
        Assert.True(f.Scheduler.ReadDeferral("target")!.DraftBlocked);
        f.Clock.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal("composer-unverified", f.Scheduler.ReadDeferral("target")!.LaneError);
        await f.Next();
        Assert.False(f.Scheduler.ReadDeferral("target")!.DraftBlocked);
        Assert.Equal(f.Clock.GetUtcNow(), f.Scheduler.ReadDeferral("target")!.Since);
        await f.ObservingFor(TimeSpan.FromMinutes(2));
        Assert.True(f.Scheduler.ReadDeferral("target")!.DraftBlocked);
    }

    [Theory]
    [InlineData(false, 51)]
    [InlineData(true, 11)]
    public async Task Busy_lanes_accept_past_the_old_count_limit_and_keep_every_message(bool owner, int count)
    {
        using var f = new Fake(dispatch: true) { Screen = (false, true) };
        var sender = new DeliverySender("user", Owner: owner);
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids)
        {
            Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Offer(id, "target", sender, "body", () => true).State);
        }
        Assert.Empty(f.Notices);
        Assert.Equal(count, f.Records.Count(r => r.State == "enqueued"));
        f.Screen = (true, true);
        while (f.Scheduler.HasPending("target"))
        {
            if (!owner && f.Sent.Count > 0 && f.Sent.Count % TargetTypingRate.MaxPerMinute == 0)
            { Assert.Equal(LaneResult.Waiting, await f.Next()); f.Clock.Advance(TimeSpan.FromMinutes(1)); }
            Assert.Equal(LaneResult.HandedOff, await f.Next());
        }
        Assert.All(ids, id => Assert.Equal(DeliveryOfferState.Delivered, f.Scheduler.Query(id, "target", sender).State));
        Assert.Equal(ids.Select(id => id.ToString()), f.Sent.Select(h => h.Id));
    }

    [Fact]
    public async Task One_idle_boundary_delivers_a_FIFO_batch_with_each_senders_own_evidence()
    {
        using var f = new Fake(dispatch: true, batch: true) { Screen = (false, true) };
        var offers = Enumerable.Range(0, 51).Select(i => (Id: Guid.NewGuid(), Sender: new DeliverySender("agent" + i))).ToArray();
        foreach (var offer in offers) { f.Scheduler.Offer(offer.Id, "target", offer.Sender, new string('x', 1000), () => true); }
        Assert.Equal(LaneResult.Waiting, await f.Next());
        f.Screen = (true, true);
        f.Sending = () => { f.Screen = (false, true); return Task.CompletedTask; };
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Single(f.Frames);
        Assert.InRange(f.Sent.Count, 2, 20);
        Assert.True(f.Sent.Count < offers.Length);
        Assert.DoesNotContain('\n', f.Frames[0]);
        Assert.Equal(offers.Take(f.Sent.Count).Select(o => o.Sender.From), f.Sent.Select(h => h.From));
        Assert.Equal(offers.Take(f.Sent.Count).Select(o => o.Id.ToString()), f.Sent.Select(h => h.Id));
        Assert.All(offers.Take(f.Sent.Count), o => Assert.Equal(DeliveryOfferState.Delivered, f.Scheduler.Query(o.Id, "target", o.Sender).State));
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(offers[f.Sent.Count].Id, "target", offers[f.Sent.Count].Sender).State);
        Assert.Equal(LaneResult.Waiting, await f.Next());
    }

    [Fact]
    public async Task A_fitting_member_that_loses_authority_during_sizing_holds_the_whole_attempt()
    {
        using var f = new Fake(dispatch: true, batch: true);
        var current = true;
        var sender = new DeliverySender("agent");
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", sender, "first", () => true);
        f.Scheduler.Offer(second, "target", sender, "second", () => current);
        f.BeforeLimit = () => current = false;
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Empty(f.Sent);
        Assert.DoesNotContain(f.Records, r => r.State == "handoff");
    }

    [Theory]
    [InlineData("\u2800")]
    [InlineData("\u0301")]
    [InlineData("\u200D")]
    public async Task Each_invisible_body_is_refused_even_behind_visible_text_but_history_is_preserved(string body)
    {
        using var f = new Fake(dispatch: true);
        var sender = new DeliverySender("agent");
        f.Scheduler.Offer(Guid.NewGuid(), "target", sender, "visible", () => true);
        Assert.Equal(DeliveryOfferState.Refused, f.Scheduler.Offer(Guid.NewGuid(), "target", sender, body, () => true).State);
        Assert.Single(f.Records);
        var id = Guid.NewGuid();
        f.Journal.Write("target", new(sender.From, id.ToString(), null, f.Clock.GetUtcNow(), "normal", 0), body, DeliveryState.Enqueued);
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Offer(id, "target", sender, body, () => false).State);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Single(f.Sent);
    }

    [Theory]
    [InlineData("\u2800")]
    [InlineData("\u200D/command")]
    [InlineData("\uFF01command")]
    public async Task Invalid_restored_bodies_are_dropped_before_authority_or_FIFO_admission(string body)
    {
        using var original = new Fake(dispatch: true);
        var sender = new DeliverySender("agent"); var id = Guid.NewGuid(); var next = Guid.NewGuid();
        original.Journal.Write("target", new(sender.From, id.ToString(), null, original.Clock.GetUtcNow(), "normal", 0),
            body, DeliveryState.Enqueued);
        original.Scheduler.Offer(next, "target", sender, "visible", () => true);
        using var f = new Fake(original.Records, dispatch: true, batch: true);
        var checkedIds = new List<Guid>();
        f.Scheduler.Restore([Saved(id, DeliveryEnvelope.NormalizeBody(body), sender), Saved(next, "visible", sender)],
            saved => { checkedIds.Add(saved.Request); return (() => true, () => false); });
        Assert.Equal([next], checkedIds);
        Assert.Equal(DeliveryOfferState.Dropped, f.Scheduler.Offer(id, "target", sender, body, () => false).State);
        Assert.Contains(f.Records, record => record.Header.Id == id.ToString() && record.State == "dropped");
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(next.ToString(), Assert.Single(f.Sent).Id);
    }

    [Fact]
    public async Task Owner_overtaking_a_batch_never_exempts_its_agents_from_the_target_rate()
    {
        using var f = new Fake(dispatch: true, batch: true);
        for (var i = 0; i < TargetTypingRate.MaxPerMinute; i++) { Assert.True(f.Scheduler.TypingRate.Allows("target", spend: true)); }
        var sender = new DeliverySender("agent");
        var first = Guid.NewGuid(); var second = Guid.NewGuid(); var owner = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", sender, "first", () => true);
        f.Scheduler.Offer(second, "target", sender, "second", () => true);
        f.Scheduler.Offer(owner, "target", Person, "owner", () => true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(owner.ToString(), Assert.Single(f.Sent).Id);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(first, "target", sender).State);
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(new[] { owner, first, second }.Select(id => id.ToString()), f.Sent.Select(h => h.Id));
        Assert.Equal(2, f.Frames.Count);
    }

    [Fact]
    public async Task A_standalone_head_that_exactly_fits_does_not_pay_a_batch_separator()
    {
        using var f = new Fake(dispatch: true, batch: true);
        var id = Guid.NewGuid(); var sender = new DeliverySender("agent");
        f.Scheduler.Offer(id, "target", sender, "body", () => true);
        f.ComposerBudget = System.Text.Encoding.UTF8.GetByteCount(DeliveryEnvelope.Format(
            Assert.Single(f.Records).Header with { Seq = "q9223372036854775807" }, "body"));
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(id.ToString(), Assert.Single(f.Sent).Id);
    }

    [Fact]
    public async Task A_batch_stops_before_a_large_UTF8_member_that_alone_is_then_refused_with_a_code()
    {
        using var f = new Fake(dispatch: true, batch: true);
        var sender = new DeliverySender("agent");
        f.Scheduler.Offer(Guid.NewGuid(), "target", sender, "first", () => true);
        f.Scheduler.Offer(Guid.NewGuid(), "target", sender, "second", () => true);
        var last = Guid.NewGuid();
        f.Scheduler.Offer(last, "target", sender, new string('\u754c', 6000), () => true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(2, f.Sent.Count);
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(last, "target", sender).State);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(Assert.Single(f.Frames)) <= 16 * 1024);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Equal(("tooLargeToVerify", DeliveryOfferState.Refused), (f.Scheduler.Query(last, "target", sender).Code, f.Scheduler.Query(last, "target", sender).State));
        f.ComposerBudget = 32 * 1024;
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Equal(2, f.Sent.Count);
    }

    // #5875: a hidden console's small visible composer refused an oversize head every 2 s, and the
    // sticky composer-unverified lane error never cleared because the queue could not drain.
    [Fact]
    public async Task An_oversize_message_to_a_hidden_console_is_refused_once_with_a_code_and_later_messages_drain()
    {
        using var f = new Fake(dispatch: true) { Screen = (true, false), ComposerBudget = 512 };
        var sender = new DeliverySender("agent");
        var big = Guid.NewGuid(); var next = Guid.NewGuid();
        f.Scheduler.Offer(big, "target", sender, new string('x', 4096), () => true);
        f.Scheduler.Offer(next, "target", sender, "short", () => true);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Equal("composer-unverified", f.Scheduler.ReadDeferral("target")!.LaneError);
        f.Screen = (true, true);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        var refused = f.Scheduler.Query(big, "target", sender);
        Assert.Equal((DeliveryOfferState.Refused, "tooLargeToVerify"), (refused.State, refused.Code));
        Assert.Equal((big.ToString(), DeliveryNoticeCause.TooLargeToVerify), Assert.Single(f.Causes));
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(next.ToString(), Assert.Single(f.Sent).Id);
        Assert.Null(f.Scheduler.ReadDeferral("target"));
        Assert.False(f.Scheduler.HasPending("target"));
        var writes = f.Disk.Count;
        await f.ObservingFor(TimeSpan.FromSeconds(10));
        Assert.Equal((writes, 1, 1), (f.Disk.Count, f.Sent.Count, f.Dispatches));
    }

    [Fact]
    public async Task An_oversize_head_revoked_during_sizing_keeps_the_revoked_authority_code()
    {
        using var f = new Fake(dispatch: true) { ComposerBudget = 512 };
        var sender = new DeliverySender("agent"); var big = Guid.NewGuid(); var revoked = false;
        f.Scheduler.Offer(big, "target", sender, new string('x', 4096), () => true, () => revoked);
        f.BeforeLimit = () => revoked = true;
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Equal("revokedAuthority", f.Scheduler.Query(big, "target", sender).Code);
    }

    [Fact]
    public async Task An_unreadable_zero_composer_budget_keeps_the_head_pending_without_a_refusal()
    {
        using var f = new Fake(dispatch: true) { ComposerBudget = 0 };
        var sender = new DeliverySender("agent"); var id = Guid.NewGuid();
        f.Scheduler.Offer(id, "target", sender, "body", () => true);
        var writes = f.Disk.Count;
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Equal((DeliveryOfferState.Pending, writes), (f.Scheduler.Query(id, "target", sender).State, f.Disk.Count));
        Assert.Empty(f.Causes);
        f.ComposerBudget = 16 * 1024;
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(DeliveryOfferState.Delivered, f.Scheduler.Query(id, "target", sender).State);
    }

    // #5876 review: a refusal at the first dispatch tick never reached a sender already told "pending". The sender's fresh read refuses at Offer.
    [Fact]
    public void An_oversize_offer_is_refused_at_send_time_only_by_a_readable_composer_budget()
    {
        using var f = new Fake(dispatch: true);
        var sender = new DeliverySender("agent");
        var big = new string('x', 4096);
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Offer(Guid.NewGuid(), "target", sender, big, () => true).State);
        var refusedId = Guid.NewGuid();
        var refused = f.Scheduler.Offer(refusedId, "target", sender, big, () => true, composerFit: t => t.Length <= 512);
        Assert.Equal((DeliveryOfferState.Refused, "tooLargeToVerify"), (refused.State, refused.Code));
        Assert.Equal("tooLargeToVerify", f.Scheduler.Offer(refusedId, "target", sender, big, () => true).Code);
        Assert.DoesNotContain(f.Records, r => r.Header.Id == refusedId.ToString() && r.State == "enqueued");
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Offer(Guid.NewGuid(), "target", sender, big, () => true, composerFit: t => t.Length <= 8192).State);
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Offer(Guid.NewGuid(), "target", sender, big, () => true, composerFit: null).State);
    }

    [Theory]
    [InlineData(" /command")]
    [InlineData("!command")]
    [InlineData("\uFF01command")]
    [InlineData("\u200D/command")]
    public async Task Prohibited_bodies_are_refused_before_entering_any_FIFO_position(string body)
    {
        using var f = new Fake(dispatch: true);
        var sender = new DeliverySender("agent");
        f.Scheduler.Offer(Guid.NewGuid(), "target", sender, "first", () => true);
        Assert.Equal(DeliveryOfferState.Refused, f.Scheduler.Offer(Guid.NewGuid(), "target", sender, body, () => true).State);
        Assert.Single(f.Records);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.False(f.Scheduler.HasPending("target"));
        Assert.Equal(DeliveryOfferState.Refused, f.Scheduler.Offer(Guid.NewGuid(), "target", sender, body, () => true).State);
    }

    [Fact]
    public async Task A_batch_rechecks_every_sender_after_waiting_for_the_typing_slot()
    {
        using var f = new Fake(dispatch: true, batch: true);
        var sender = new DeliverySender("agent"); var current = true;
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", sender, "first", () => true);
        f.Scheduler.Offer(second, "target", sender, "second", () => current);
        await f.Gate.WaitToTypeAsync();
        var waiting = f.Next();
        current = false; f.Gate.DoneTyping();
        Assert.Equal(LaneResult.Waiting, await waiting);
        Assert.Empty(f.Sent);
        Assert.DoesNotContain(f.Records, r => r.State == "handoff");
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(first.ToString(), Assert.Single(f.Sent).Id);
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(second, "target", sender).State);
    }

    [Theory]
    [InlineData("result")]
    [InlineData("throws")]
    [InlineData("journal")]
    public async Task Every_member_of_an_uncertain_batch_stays_unconfirmed_without_retry(string failure)
    {
        using var f = new Fake(dispatch: true, batch: true) { DispatchResult = new(failure == "journal" ? AnswerOutcome.Delivered : AnswerOutcome.Unconfirmed) };
        var sender = new DeliverySender("agent");
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids) { f.Scheduler.Offer(id, "target", sender, "body", () => true); }
        f.Sending = () => { if (failure == "throws") { throw new IOException("injector"); } f.FailWrite = failure == "journal"; return Task.CompletedTask; };
        if (failure == "throws") { await Assert.ThrowsAsync<IOException>(() => f.Next()); }
        else { Assert.Equal(LaneResult.Unconfirmed, await f.Next()); }
        Assert.Equal(ids.Length, f.Sent.Count);
        Assert.All(ids, id => Assert.Equal(DeliveryOfferState.Unconfirmed, f.Scheduler.Query(id, "target", sender).State));
        Assert.Equal(ids.Length, f.Causes.Count);
        await f.Next();
        Assert.Single(f.Frames);
    }

    [Fact]
    public async Task A_failed_second_reservation_sends_no_batch_keys_and_freezes_the_lane()
    {
        using var f = new Fake(dispatch: true, batch: true);
        var sender = new DeliverySender("agent");
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", sender, "first", () => true);
        f.Scheduler.Offer(second, "target", sender, "second", () => true);
        var lanes = (System.Collections.IDictionary)typeof(DeliveryLaneScheduler).GetField("sessions",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(f.Scheduler)!;
        var target = lanes["target"]!;
        var queue = (System.Collections.ICollection)target.GetType().GetField("Queueable")!.GetValue(target)!;
        List<int> depths = [];
        f.Writing = () => depths.Add(queue.Count);
        f.FailWriteAt = 3;
        await Assert.ThrowsAsync<IOException>(() => f.Next());
        Assert.Equal(new[] { 2, 2 }, depths.Take(2));
        Assert.Single(queue.Cast<object>());
        Assert.Empty(f.Sent); Assert.Empty(f.Frames);
        Assert.True(f.Scheduler.Uncertain);
        Assert.Equal(DeliveryOfferState.Unconfirmed, f.Scheduler.Query(first, "target", sender).State);
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(second, "target", sender).State);
        Assert.Equal(LaneResult.Waiting, await f.Next());
    }

    [Fact]
    public async Task A_full_target_window_keeps_agents_out_of_an_owner_batch_without_blocking_the_owner()
    {
        using var f = new Fake(dispatch: true, batch: true); f.Grant();
        for (var i = 0; i < TargetTypingRate.MaxPerMinute; i++)
        { Assert.True(f.Scheduler.TypingRate.Allows("target", spend: true)); }
        var owner = Guid.NewGuid(); var agent = Guid.NewGuid();
        f.Scheduler.Offer(owner, "target", Person, "owner", () => true); f.Urgent(agent);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(owner.ToString(), Assert.Single(f.Sent).Id);
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(agent, "target", new("agent")).State);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal([owner.ToString(), agent.ToString()], f.Sent.Select(h => h.Id));
    }

    [Fact]
    public async Task A_late_owner_reply_is_its_own_turn_typed_as_written_ahead_of_queued_agents()
    {
        using var f = new Fake(dispatch: true, batch: true); f.Grant();
        var first = Guid.NewGuid(); var agent = Guid.NewGuid(); var late = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", Person, "first", () => true);
        f.Urgent(agent);
        await f.Gate.WaitToTypeAsync();
        var waiting = f.Next();
        f.Scheduler.Offer(late, "target", Person, "late owner", () => true);
        f.Gate.DoneTyping();
        Assert.Equal(LaneResult.HandedOff, await waiting);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal([first.ToString(), late.ToString(), agent.ToString()], f.Sent.Select(h => h.Id));
        Assert.Equal(["first", "late owner"], f.Frames.Take(2));
        Assert.StartsWith("[ab:", f.Frames[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_batch_rechecks_every_member_after_waiting_and_keeps_unknown_members_pending()
    {
        using var f = new Fake(dispatch: true, batch: true);
        var first = Guid.NewGuid(); var second = Guid.NewGuid(); var current = true;
        f.Scheduler.Offer(first, "target", new("a"), "first", () => true);
        f.Scheduler.Offer(second, "target", new("b"), "second", () => current);
        await f.Gate.WaitToTypeAsync();
        var waiting = f.Next(); current = false; f.Gate.DoneTyping();
        Assert.Equal(LaneResult.Waiting, await waiting); Assert.Empty(f.Sent);
        Assert.DoesNotContain(f.Records, r => r.State == "handoff");
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(first.ToString(), Assert.Single(f.Sent).Id);
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(second, "target", new("b")).State);
        current = true; await f.Next();
        Assert.Equal([first.ToString(), second.ToString()], f.Sent.Select(h => h.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_batch_preserves_each_sender_and_settles_each_UUID_without_replay(bool confirmed)
    {
        using var f = new Fake(dispatch: true, batch: true)
        { DispatchResult = new(confirmed ? AnswerOutcome.Delivered : AnswerOutcome.Unconfirmed) };
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", new("a"), "first", () => true);
        f.Scheduler.Offer(second, "target", new("b"), "second", () => true);
        Assert.Equal(confirmed ? LaneResult.HandedOff : LaneResult.Unconfirmed, await f.Next());
        Assert.Equal(1, f.Dispatches);
        Assert.Equal(["agent:a", "agent:b"], f.Sent.Select(h => h.From));
        Assert.Equal(["q1", "q2"], f.Sent.Select(h => h.Seq));
        for (var i = 1; i < TargetTypingRate.MaxPerMinute; i++)
        { Assert.True(f.Scheduler.TypingRate.Allows("target", spend: true)); }
        Assert.False(f.Scheduler.TypingRate.Allows("target"));
        Assert.Equal(confirmed ? DeliveryOfferState.Delivered : DeliveryOfferState.Unconfirmed, f.Scheduler.Query(first, "target", new("a")).State);
        Assert.Equal(confirmed ? DeliveryOfferState.Delivered : DeliveryOfferState.Unconfirmed, f.Scheduler.Query(second, "target", new("b")).State);
        using var restarted = new Fake(f.Records, dispatch: true, batch: true);
        Assert.False(restarted.Journal.RecoverPending("target", first, "first", out _));
        Assert.False(restarted.Journal.RecoverPending("target", second, "second", out _));
    }

    [Fact]
    public async Task A_batch_bounds_the_UTF8_burst_not_the_accepted_backlog()
    {
        using var f = new Fake(dispatch: true, batch: true);
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids)
        { Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Offer(id, "target", new("a"), new string('\u00E9', Limits.ReplyText / 6), () => true).State); }
        await f.Next();
        Assert.Equal(ids.Take(2).Select(id => id.ToString()), f.Sent.Select(h => h.Id));
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(f.LastFrame!) <= Limits.ReplyText);
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(ids[2], "target", new("a")).State);
        await f.Next(); Assert.Equal(2, f.Dispatches);
        Assert.Equal(ids.Select(id => id.ToString()), f.Sent.Select(h => h.Id));
    }

    [Fact]
    public async Task A_partial_batch_reservation_failure_sends_no_keys_and_returns_keys_marked_UUIDs_to_pending()
    {
        using var f = new Fake(dispatch: true, batch: true);
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", new("a"), "first", () => true);
        f.Scheduler.Offer(second, "target", new("b"), "second", () => true);
        f.FailAtWrite = f.Disk.Count + 1;
        await Assert.ThrowsAsync<IOException>(() => f.Next());
        Assert.Equal(0, f.Dispatches); Assert.Empty(f.Sent);
        // #6414: the first reservation is keys-marked with no Typed after it, so no key went and it returns to pending.
        using var restarted = new Fake(f.Records, dispatch: true, batch: true);
        Assert.True(restarted.Journal.RecoverPending("target", first, "first", out _));
        Assert.True(restarted.Journal.RecoverPending("target", second, "second", out _));
    }

    [Fact]
    public async Task A_typed_marker_that_is_not_durable_sends_no_keys_and_the_batch_returns_to_pending_after_restart()
    {
        using var f = new Fake(dispatch: true, batch: true);
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", new("a"), "first", () => true);
        f.Scheduler.Offer(second, "target", new("b"), "second", () => true);
        f.FailAtWrite = f.Disk.Count + 2;
        await f.Next();
        Assert.Equal(0, f.Dispatches); Assert.Empty(f.Frames);
        Assert.True(f.Journal.Uncertain);
        Assert.DoesNotContain(f.Records, r => r.State == "typed");
        using var restarted = new Fake(f.Records, dispatch: true, batch: true);
        Assert.True(restarted.Journal.RecoverPending("target", first, "first", out _));
        Assert.True(restarted.Journal.RecoverPending("target", second, "second", out _));
    }

    [Fact]
    public async Task Queue_reads_show_pending_metadata_without_handing_off_or_writing_evidence()
    {
        using var f = new Fake();
        var id = Guid.NewGuid().ToString();
        f.Scheduler.Enqueue("target", new("agent:user (Sender)", id, null, f.Clock.GetUtcNow(), "fyi", 0),
            "first line\nsecond line", DeliveryClass.Agent);
        f.Add("another", session: "other");
        var writes = f.Disk.Count;
        f.Clock.Advance(TimeSpan.FromSeconds(15));
        var queue = f.Scheduler.ReadQueue("target");
        var message = Assert.Single(queue.Messages);
        Assert.True(queue.Available);
        Assert.False(queue.Durable);
        Assert.Equal(1, queue.Count);
        Assert.Equal(("agent:user (Sender)", "fyi", "first line", 15L),
            (message.Sender, message.Priority, message.Preview, message.AgeSeconds));
        Assert.Equal(System.Text.Encoding.UTF8.GetByteCount("first line second line"), message.SizeBytes);
        Assert.Null(message.Owner);
        Assert.Equal(writes, f.Disk.Count);
        Assert.Empty(f.Sent);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Empty(f.Scheduler.ReadQueue("target").Messages);
    }

    [Fact]
    public void Queue_reads_mark_only_the_owners_own_entries_as_the_owner()
    {
        using var f = new Fake();
        var (owner, agent) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
        f.Scheduler.Enqueue("target", new("agent:user (Owner)", owner, null, f.Clock.GetUtcNow(), "urgent", 0), "steer", DeliveryClass.Owner);
        // The envelope's display text claims the owner; only the lane's own class decides.
        f.Scheduler.Enqueue("target", new("agent:user (Owner)", agent, null, f.Clock.GetUtcNow(), "normal", 0), "claims", DeliveryClass.Agent);
        var messages = f.Scheduler.ReadQueue("target").Messages;
        Assert.True(messages.Single(m => m.Request == owner).Owner);
        Assert.Null(messages.Single(m => m.Request == agent).Owner);
    }

    [Fact]
    public void Queue_reads_bound_the_wire_size_and_do_not_recreate_restart_lost_payloads()
    {
        using var f = new Fake();
        for (var i = 0; i < 30; i++)
        {
            f.Scheduler.Enqueue("target", new("agent:user", "m" + i, null, f.Clock.GetUtcNow(), "normal", 0),
                string.Concat(Enumerable.Repeat(char.ConvertFromUtf32(0x1f600), 100)), DeliveryClass.Agent);
        }
        var queue = f.Scheduler.ReadQueue("target");
        Assert.Equal(30, queue.Count);
        Assert.True(queue.Truncated);
        Assert.InRange(queue.Messages.Count, 1, 20);
        Assert.True(ProtocolJson.ByteCount(queue) <= 8 * 1024);
        Assert.All(queue.Messages, m =>
        {
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(m.Preview) <= 160);
            Assert.Equal(400, m.SizeBytes);
        });
        using var restarted = new Fake(f.Records);
        Assert.Empty(restarted.Scheduler.ReadQueue("target").Messages);
        Assert.Empty(restarted.Disk);
    }

    [Fact]
    public async Task Revocation_tells_the_sender_with_its_own_closed_cause()
    {
        using var f = new Fake(dispatch: true);
        var id = Guid.NewGuid(); var revoked = false;
        f.Scheduler.Offer(id, "target", new("user"), "body", () => true, () => revoked);
        revoked = true;
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Equal((id.ToString(), DeliveryNoticeCause.RevokedAuthority), Assert.Single(f.Causes));
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("journal")]
    [InlineData("result")]
    public async Task A_handoff_that_cannot_be_confirmed_is_told_with_the_unconfirmed_cause(string failure)
    {
        using var f = new Fake(dispatch: true);
        if (failure == "result") { f.DispatchResult = new(AnswerOutcome.Unconfirmed); }
        var id = Guid.NewGuid();
        f.Scheduler.Offer(id, "target", new("user"), "body", () => true);
        f.Sending = () =>
        {
            if (failure == "throws") { throw new IOException("injector"); }
            f.FailWrite = failure == "journal"; return Task.CompletedTask;
        };
        if (failure == "throws") { await Assert.ThrowsAsync<IOException>(() => f.Next()); }
        else { Assert.Equal(LaneResult.Unconfirmed, await f.Next()); }
        Assert.Equal((id.ToString("D"), DeliveryNoticeCause.Unconfirmed), Assert.Single(f.Causes));
    }

    [Fact]
    public async Task A_confirmed_delivery_raises_no_notice()
    {
        using var f = new Fake(dispatch: true);
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("user"), "body", () => true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Empty(f.Causes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_direct_send_path_tells_an_unconfirmed_handoff_with_the_same_cause(bool throws)
    {
        using var f = new Fake();
        f.Add("direct");
        f.Sending = () =>
        {
            if (throws) { throw new IOException("injector"); }
            f.FailWrite = true; return Task.CompletedTask;
        };
        if (throws) { await Assert.ThrowsAsync<IOException>(() => f.Next()); }
        else { Assert.Equal(LaneResult.Unconfirmed, await f.Next()); }
        Assert.Contains(("direct", DeliveryNoticeCause.Unconfirmed), f.Causes);
    }

    [Fact]
    public async Task A_revocation_notice_can_reenter_after_the_item_is_removed()
    {
        using var f = new Fake(dispatch: true);
        var revoked = false;
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("user"), "body", () => true, () => revoked);
        f.Noticing = () => { f.Noticing = null; Assert.True(f.Add("reentrant")); };
        revoked = true;
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Single(f.Records, r => r.State == "dropped");
        Assert.True(f.Scheduler.HasPending("target"));
    }

    [Fact]
    public async Task Person_granted_agent_urgent_overtakes_queued_work_and_consumes_one_grant()
    {
        using var f = new Fake(dispatch: true); f.Grant();
        var queued = Guid.NewGuid(); var urgent = Guid.NewGuid();
        f.Scheduler.Offer(queued, "target", new("agent"), "body", () => true);
        Assert.Equal(DeliveryOfferState.Pending, f.Urgent(urgent).State);
        Assert.Single(f.Records, r => r.State == "priority" && r.Reason == "consumed" && r.Header.Id == urgent.ToString());
        f.Screen = (false, true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.False(f.LastRequireIdle);
        Assert.Equal(urgent.ToString(), Assert.Single(f.Sent).Id);
        Assert.Equal("u1", f.Sent[0].Seq);
        Assert.Contains(f.Records, r => r.State == "enqueued" && r.Header.Id == urgent.ToString() && r.Header.Priority == "urgent");
    }

    [Fact]
    public async Task Agent_urgent_without_a_capability_is_demoted_truthfully_and_waits_for_idle()
    {
        using var f = new Fake(dispatch: true) { Screen = (false, true) };
        var id = Guid.NewGuid(); var status = f.Urgent(id);
        Assert.Equal(DeliveryOfferState.Pending, status.State);
        Assert.Contains("no-capability", status.Reason);
        Assert.Contains("no-capability", f.Scheduler.Query(id, "target", new("agent")).Reason);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Empty(f.Sent);
        Assert.DoesNotContain(f.Records, r => r.Reason == "consumed");
        Assert.Contains(f.Records, r => r.State == "enqueued" && r.Header.Priority == "normal");
    }

    [Fact]
    public void Missing_reason_is_refused_naming_the_target_and_spends_nothing()
    {
        using var f = new Fake(dispatch: true); f.Grant();
        var status = f.Urgent(Guid.NewGuid(), " ");
        Assert.Equal(DeliveryOfferState.Refused, status.State);
        Assert.Contains("target", status.Reason); Assert.Contains("missing-reason", status.Reason);
        Assert.DoesNotContain(f.Records, r => r.Reason is "granted" or "consumed");
    }

    [Fact]
    public void An_urgent_offer_after_ten_owner_messages_consumes_its_grant_once()
    {
        using var f = new Fake(dispatch: true); f.Grant(1);
        for (var i = 0; i < 10; i++) { f.Scheduler.Offer(Guid.NewGuid(), "target", new("user", Owner: true), "owner", () => true); }
        var id = Guid.NewGuid(); var status = f.Urgent(id);
        Assert.Equal(DeliveryOfferState.Pending, status.State);
        Assert.Equal(DeliveryOfferState.Pending, f.Urgent(id).State);
        Assert.Single(f.Records, r => r.Reason == "consumed");
        Assert.Contains("quota", f.Urgent(Guid.NewGuid()).Reason);
    }

    [Fact]
    public async Task Revoked_capability_demotes_the_pending_urgent_item_before_any_key_is_sent()
    {
        using var f = new Fake(dispatch: true); var cap = f.Grant();
        var id = Guid.NewGuid(); f.Urgent(id);
        f.Journal.RevokePriority(cap.Id, Person, Receiver, () => true, f.Clock.GetUtcNow());
        f.Screen = (false, true);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Empty(f.Sent);
        Assert.Contains(f.Records, r => r.State == "demoted" && r.Header.Id == id.ToString() && r.Header.Priority == "normal");
        f.Screen = (true, true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.True(f.LastRequireIdle); Assert.Equal("q1", Assert.Single(f.Sent).Seq);
    }

    [Fact]
    public async Task Pending_offer_owns_no_reply_slot_and_dedupes_bound_sender_target_body()
    {
        using var f = new Fake(dispatch: true) { Screen = (false, true) };
        var id = Guid.NewGuid(); var sender = new DeliverySender("user", "Friendly");
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Offer(id, "target", sender, "e\u00AD\u0301", () => f.Active).State);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Empty(f.Sent);
        Assert.Equal(DeliveryOfferState.Refused, f.Scheduler.Offer(id, "target", sender, "changed", () => true).State);
        Assert.Equal(DeliveryOfferState.Refused, f.Scheduler.Query(id, "other", sender).State);
        Assert.Equal(DeliveryOfferState.Refused, f.Scheduler.Query(id, "target", new("other")).State);
        f.Screen = (true, true);
        await f.Next().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(sender, f.LastSender); Assert.True(f.LastRequireIdle);
        Assert.Equal(1, Assert.Single(f.Sent).N);
        Assert.Equal("q1", f.Sent[0].Seq);
        Assert.Equal(DeliveryOfferState.Delivered, f.Scheduler.Query(id, "target", sender).State);
        f.Active = false;
        Assert.Equal(DeliveryOfferState.Delivered, f.Scheduler.Offer(id, "target", sender, "e\u00AD\u0301", () => f.Active).State);
        await f.Next(); Assert.Single(f.Sent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Post_handoff_journal_failure_never_reports_delivery_or_admits_more_work(bool confirmed)
    {
        using var f = new Fake(dispatch: true) { DispatchResult = new(confirmed ? AnswerOutcome.Delivered : AnswerOutcome.Unconfirmed) };
        var id = Guid.NewGuid(); var sender = new DeliverySender("user");
        f.Scheduler.Offer(id, "target", sender, "body", () => true);
        f.Sending = () => { f.FailWrite = true; return Task.CompletedTask; };
        Assert.Equal(LaneResult.Unconfirmed, await f.Next());
        Assert.Equal(DeliveryOfferState.Unconfirmed, f.Scheduler.Offer(id, "target", sender, "body", () => true).State);
        Assert.Throws<InvalidOperationException>(() => f.Scheduler.Offer(Guid.NewGuid(), "target", sender, "more", () => true));
    }

    [Fact]
    public async Task Owner_overtakes_a_pending_offer_before_ReplyService_gets_the_shared_slot()
    {
        using var f = new Fake(dispatch: true, batch: true);
        var agent = Guid.NewGuid(); var owner = Guid.NewGuid();
        f.Scheduler.Offer(agent, "target", new("agent"), "body", () => true);
        await f.Gate.WaitToTypeAsync();
        var waiting = f.Next();
        f.Scheduler.Offer(owner, "target", new("user", Owner: true), "owner", () => true);
        f.Gate.DoneTyping();
        Assert.Equal(LaneResult.Waiting, await waiting);
        f.Screen = (false, true); await f.Next(); Assert.False(f.LastRequireIdle);
        f.Screen = (true, true); await f.Next();
        Assert.Equal(new[] { owner.ToString(), agent.ToString() }, f.Sent.Select(h => h.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restart_and_same_id_never_resubmit_handoff_or_promote_Typed_to_delivered(bool handoff)
    {
        using var f = new Fake(dispatch: true) { DispatchResult = new(AnswerOutcome.Unconfirmed) { Stage = ReplyStage.Typed } };
        var id = Guid.NewGuid(); var sender = new DeliverySender("user");
        f.Scheduler.Offer(id, "target", sender, "body", () => true);
        if (handoff) { await f.Next(); Assert.Equal(DeliveryOfferState.Unconfirmed, f.Scheduler.Query(id, "target", sender).State); }
        using var restarted = new Fake(f.Records, dispatch: true);
        Assert.Equal(handoff ? DeliveryOfferState.Unconfirmed : DeliveryOfferState.Dropped, restarted.Scheduler.Offer(id, "target", sender, "body", () => true).State);
        await restarted.Next(); Assert.Empty(restarted.Sent);
    }

    [Fact]
    public async Task Revoked_authority_and_failed_handoff_flush_send_zero_keys()
    {
        using var f = new Fake(dispatch: true);
        var id = Guid.NewGuid(); var sender = new DeliverySender("user");
        f.Scheduler.Offer(id, "target", sender, "body", () => f.Active);
        f.Active = false;
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Offer(id, "target", sender, "body", () => true).State);
        await f.Next(); Assert.Empty(f.Sent);
        f.Active = true; f.FailWrite = true;
        await Assert.ThrowsAsync<IOException>(() => f.Next());
        Assert.Empty(f.Sent);
        Assert.DoesNotContain(f.Records, r => r.State == "handoff");
    }

    static DeliveryQueueItem Saved(Guid id, string body, DeliverySender sender) =>
        new(id, "target", "target", sender, body, "account", new(42, DateTimeOffset.UnixEpoch), DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task An_update_drains_active_typing_then_readopts_only_the_checkpointed_pending_delivery()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var folder = Path.Combine(Path.GetTempPath(), "ab-update-drain-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new DeliveryQueueStore(folder);
            using var original = new Fake(dispatch: true, store: store);
            var active = Saved(Guid.NewGuid(), "active payload", new("sender-a"));
            var pending = Saved(Guid.NewGuid(), "pending payload", new("sender-b"));
            foreach (var item in new[] { active, pending })
            {
                Assert.Equal(DeliveryOfferState.Queued, original.Scheduler.Offer(item.Request, item.Target,
                    item.Sender, item.Body, () => true, durable: item).State);
            }
            var typing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            original.Sending = () => { typing.SetResult(); return finish.Task; };
            var delivery = original.Next();
            await typing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var stops = new PlannedStops(original.Gate, TimeSpan.FromSeconds(5), original.Logs.Add);
            var stop = stops.PrepareStopAsync();
            Assert.False(stop.IsCompleted);
            Assert.Null(original.Gate.TryEnterDelivery());
            finish.SetResult();
            Assert.Equal(LaneResult.HandedOff, await delivery);
            using var lease = await stop;
            Assert.NotNull(lease);
            Assert.Equal(DeliveryState.Delivered, original.Journal.State(active.Target, active.Request.ToString()));

            var reopenedStore = new DeliveryQueueStore(folder);
            using var reopened = new Fake(original.Records, dispatch: true, store: reopenedStore);
            var current = false;
            reopened.Scheduler.Restore(reopenedStore.ReadAll(Assert.Fail), _ => (() => current, () => false));
            Assert.Equal(LaneResult.Waiting, await reopened.Next());
            Assert.Empty(reopened.Sent);
            current = true;
            Assert.Equal(LaneResult.HandedOff, await reopened.Next());
            Assert.Equal(pending.Request.ToString(), Assert.Single(reopened.Sent).Id);
            Assert.Equal(DeliveryOfferState.Delivered, reopened.Scheduler.Offer(active.Request, active.Target,
                active.Sender, active.Body, () => true).State);
            Assert.Equal(LaneResult.Waiting, await reopened.Next());
            Assert.Equal(1, original.Dispatches);
            Assert.Equal(1, reopened.Dispatches);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_senders_to_one_session_never_swap_or_lose_a_message(bool restart)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var folder = Path.Combine(Path.GetTempPath(), "ab-two-senders-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new DeliveryQueueStore(folder);
            using var original = new Fake(dispatch: true, store: store) { Screen = (false, true) };
            DeliveryQueueItem[] messages =
            [
                Saved(Guid.NewGuid(), "first sender payload", new("sender-a")),
                Saved(Guid.NewGuid(), "second sender payload", new("sender-b")),
            ];
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ready = messages.Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
            var offers = messages.Select((message, index) => Task.Run(async () =>
            {
                ready[index].SetResult();
                await start.Task;
                return original.Scheduler.Offer(message.Request, message.Target, message.Sender,
                    message.Body, () => true, durable: message);
            })).ToArray();
            try { await Task.WhenAll(ready.Select(signal => signal.Task)).WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { start.TrySetResult(); }
            Assert.All(await Task.WhenAll(offers).WaitAsync(TimeSpan.FromSeconds(5)),
                status => Assert.Equal(DeliveryOfferState.Queued, status.State));
            Assert.Equal(LaneResult.Waiting, await original.Next());
            Assert.Empty(original.Sent);
            var enqueued = original.Records.Where(record => record.State == "enqueued").ToArray();
            Assert.Equal(2, enqueued.Length);
            Assert.All(messages, message =>
            {
                var record = Assert.Single(enqueued, record => record.Header.Id == message.Request.ToString());
                Assert.Equal(message.Target, record.Session);
                Assert.Equal(message.Sender.From, record.Header.From);
                Assert.True(original.Journal.MatchesOffer(record, message.Body));
            });
            var saved = store.ReadAll(Assert.Fail);
            Assert.Equal(messages.OrderBy(message => message.Request), saved.OrderBy(message => message.Request));
            using var recovered = restart ? new Fake(original.Records, dispatch: true) : null;
            if (recovered is not null)
            {
                var recoveryInput = enqueued.Reverse()
                    .Select(record => saved.Single(message => message.Request.ToString() == record.Header.Id)).ToArray();
                Assert.False(enqueued.Select(record => record.Header.Id)
                    .SequenceEqual(recoveryInput.Select(message => message.Request.ToString())));
                recovered.Scheduler.Restore(recoveryInput, _ => (() => true, () => false));
            }
            var receiver = recovered ?? original;
            var delivered = new List<DeliveryEntry>();
            receiver.Sending = () =>
            {
                delivered.Add(Assert.Single(DeliveryEnvelope.Parse("target", receiver.LastFrame!, receiver.Journal.VerifyHandoff)));
                return Task.CompletedTask;
            };
            receiver.Screen = (true, true);
            foreach (var record in enqueued)
            {
                Assert.Equal(LaneResult.HandedOff, await receiver.Next());
                Assert.Equal(record.Header.Id, receiver.Sent[^1].Id);
            }
            Assert.Equal(new[] { "q1", "q2" }, delivered.Select(entry => entry.Header!.Seq));
            Assert.All(messages, message =>
            {
                var entry = Assert.Single(delivered, entry => entry.Header?.Id == message.Request.ToString());
                Assert.Equal(message.Sender.From, entry.Header!.From);
                Assert.Equal(message.Body, entry.Text);
                Assert.Equal(DeliveryOfferState.Delivered, receiver.Scheduler.Query(message.Request, message.Target, message.Sender).State);
                Assert.Equal(DeliveryOfferState.Refused, receiver.Scheduler.Query(message.Request, message.Target,
                    messages.Single(other => other.Request != message.Request).Sender).State);
                Assert.Equal(DeliveryOfferState.Delivered, receiver.Scheduler.Offer(message.Request, message.Target,
                    message.Sender, message.Body, () => true).State);
            });
            Assert.Equal(LaneResult.Waiting, await receiver.Next());
            Assert.Equal(2, receiver.Dispatches);
            Assert.Empty(receiver.Notices);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    [Fact]
    public async Task A_refused_journal_write_reports_failure_to_the_sender_without_accepting_its_message()
    {
        using var f = new Fake(dispatch: true) { Screen = (false, true) };
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        var firstSender = new DeliverySender("sender-a"); var secondSender = new DeliverySender("sender-b");
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Offer(first, "target", firstSender, "first", () => true).State);
        f.FailWrite = true;
        var error = Assert.Throws<IOException>(() => f.Scheduler.Offer(second, "target", secondSender, "second", () => true));
        Assert.Equal("full", error.Message);
        Assert.True(f.Journal.Uncertain);
        Assert.Equal(first.ToString(), Assert.Single(f.Records).Header.Id);
        Assert.Null(f.Journal.State("target", second.ToString()));
        var status = f.Scheduler.Query(second, "target", secondSender);
        Assert.Equal(DeliveryOfferState.Refused, status.State);
        Assert.False(string.IsNullOrWhiteSpace(status.Reason));
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(first, "target", firstSender).State);
        f.FailWrite = false; f.Screen = (true, true);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Empty(f.Sent);
        Assert.Throws<InvalidOperationException>(() => f.Scheduler.Offer(second, "target", secondSender, "second", () => true));
    }

    [Fact]
    public async Task Quarantined_handoff_followed_by_authentic_enqueue_never_restores_or_submits_again()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var folder = Path.Combine(Path.GetTempPath(), "ab-quarantined-handoff-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new DeliveryQueueStore(folder);
            using var original = new Fake(dispatch: true, store: store);
            var saved = Saved(Guid.NewGuid(), "protected payload", new("user"));
            Assert.Equal(DeliveryOfferState.Queued, original.Scheduler.Offer(saved.Request, saved.Target, saved.Sender,
                saved.Body, () => true, durable: saved).State);
            original.Grant();
            Assert.Equal(LaneResult.HandedOff, await original.Next());
            Assert.Single(original.Sent);
            var enqueue = Assert.Single(original.Records, r => r.State == "enqueued");
            var fact = Assert.Single(original.Records, r => r.State == "priority");
            var handoff = Assert.Single(original.Records, r => r.State == "handoff") with { PriorityReason = "damaged" };
            using var restarted = new Fake([enqueue, fact, handoff, enqueue], dispatch: true);
            Assert.True(store.Save(saved));
            var payloads = new DeliveryQueueStore(folder).ReadAll(Assert.Fail);
            Assert.Equal(saved, Assert.Single(payloads));
            restarted.Scheduler.Restore(payloads, _ => (() => true, () => false));
            Assert.Empty(restarted.Scheduler.PendingTargets());
            Assert.Equal(DeliveryOfferState.Unconfirmed, restarted.Scheduler.Query(saved.Request, saved.Target, saved.Sender).State);
            Assert.Equal(LaneResult.Waiting, await restarted.Next());
            Assert.Empty(restarted.Sent);
            Assert.DoesNotContain(restarted.Records, r => r.State == "handoff");
            Assert.Throws<InvalidOperationException>(() =>
                restarted.Journal.ReserveHandoff(saved.Target, enqueue.Header, saved.Body, 'q'));
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    sealed class FailingResealAnchor(string tail) : IPriorityAnchor
    {
        public byte[]? Load() => JsonSerializer.SerializeToUtf8Bytes(new { n = 1, tail });
        public void Store(byte[] head) => throw new IOException("seal unavailable");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Failed_startup_reseal_refuses_normal_and_owner_durable_offers_before_storage(bool owner)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var folder = Path.Combine(Path.GetTempPath(), "ab-uncertain-offer-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var original = new Fake(); original.Grant(); original.Grant();
            var store = new DeliveryQueueStore(folder);
            using var restarted = new Fake(original.Records, dispatch: true,
                anchor: new FailingResealAnchor(original.Records[0].Hmac), store: store);
            Assert.True(restarted.Journal.Uncertain);
            var saved = Saved(Guid.NewGuid(), "body", new("user", Owner: owner));
            Assert.Throws<InvalidOperationException>(() => restarted.Scheduler.Offer(saved.Request, saved.Target,
                saved.Sender, saved.Body, () => true, durable: saved));
            Assert.Empty(store.ReadAll(Assert.Fail)); Assert.Empty(restarted.Records);
            Assert.Empty(restarted.Scheduler.PendingTargets()); Assert.Empty(restarted.Sent);
            Assert.Null(restarted.Gate.TryExclude(TimeSpan.FromSeconds(5), out var blocker));
            Assert.Equal(DeliveryGate.Blocker.JournalUncertain, blocker);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Explicit_revocation_seen_in_the_final_fence_cannot_renew_and_a_new_offer_proceeds(bool restored)
    {
        var old = Guid.NewGuid(); var next = Guid.NewGuid(); var sender = new DeliverySender("user");
        var revoked = false;
        using var original = new Fake(dispatch: true);
        original.Scheduler.Offer(old, "target", sender, "old", () => true);
        using var f = new Fake(restored ? original.Records : null, dispatch: true);
        if (restored) { f.Scheduler.Restore([Saved(old, "old", sender)], _ => (() => true, () => revoked)); }
        else { f.Scheduler.Offer(old, "target", sender, "old", () => true, () => revoked); }
        await f.Gate.WaitToTypeAsync();
        var waiting = f.Next();
        revoked = true; f.Gate.DoneTyping();
        Assert.Equal(LaneResult.Waiting, await waiting.WaitAsync(TimeSpan.FromSeconds(2)));
        revoked = false;
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Equal(DeliveryOfferState.Dropped, f.Scheduler.Offer(old, "target", sender, "old", () => true).State);
        Assert.Contains(f.Notices, notice => notice.Id == old.ToString() && notice.Reason.Contains("revoked authority"));
        f.Scheduler.Offer(next, "target", sender, "new", () => true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(next.ToString(), Assert.Single(f.Sent).Id);
    }

    [Fact]
    public async Task Restart_restores_latest_lane_entry_order_when_receipt_timestamps_tie()
    {
        using var original = new Fake(dispatch: true);
        var urgent = Guid.NewGuid(); var normal = Guid.NewGuid(); var sender = new DeliverySender("user");
        original.Scheduler.Offer(urgent, "target", Person, "first", () => true);
        original.Scheduler.Offer(normal, "target", sender, "second", () => true);
        var header = original.Records[0].Header with { Priority = "normal" };
        original.Journal.Write("target", header, "first", DeliveryState.Demoted, reason: "lapsed");
        Assert.Single(original.Records.Select(r => r.Header.At).Distinct());
        using var f = new Fake(original.Records, dispatch: true);
        f.Scheduler.Restore([Saved(urgent, "first", Person), Saved(normal, "second", sender)], _ => (() => true, () => false));
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal([normal.ToString(), urgent.ToString()], f.Sent.Select(h => h.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mixed_priority_restart_recovers_normal_work_and_demotes_agent_urgent_without_restoring_its_grant(bool demoted)
    {
        using var original = new Fake(dispatch: true); original.Grant();
        var normal = Guid.NewGuid(); var urgent = Guid.NewGuid(); var sender = new DeliverySender("agent");
        original.Urgent(urgent);
        original.Scheduler.Offer(normal, "target", sender, "body", () => true);
        if (demoted)
        {
            original.Journal.RevokePriority(original.Records[0].Capability!.Id, Person, Receiver, () => true, original.Clock.GetUtcNow());
            Assert.Equal(LaneResult.Waiting, await original.Next());
        }
        using var f = new Fake(original.Records, dispatch: true, batch: true);
        f.Scheduler.Restore([Saved(urgent, "body", sender), Saved(normal, "body", sender)], _ => (() => true, () => false));
        Assert.Equal(DeliveryOfferState.Queued, f.Scheduler.Query(normal, "target", sender).State);
        if (!demoted) { Assert.Equal(LaneResult.Waiting, await f.Next()); }
        Assert.Empty(f.Sent);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Equal([normal.ToString(), urgent.ToString()], f.Sent.Select(h => h.Id));
        Assert.All(f.Sent, h => Assert.Equal("normal", h.Priority));
    }

    [Fact]
    public async Task A_failed_revocation_flush_preserves_pending_evidence_and_freezes_without_a_drop_notice()
    {
        using var f = new Fake(dispatch: true);
        var id = Guid.NewGuid(); var sender = new DeliverySender("user"); var revoked = false;
        f.Scheduler.Offer(id, "target", sender, "body", () => true, () => revoked);
        revoked = true; f.FailWrite = true;
        await Assert.ThrowsAsync<IOException>(() => f.Next());
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(id, "target", sender).State);
        Assert.Empty(f.Sent); Assert.Empty(f.Notices);
        Assert.DoesNotContain(f.Records, record => record.State == "dropped");
        f.FailWrite = false;
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Throws<InvalidOperationException>(() => f.Scheduler.Offer(Guid.NewGuid(), "target", sender, "new", () => true));
    }

    [Fact]
    public async Task Owner_is_first_in_same_second_burst_and_lanes_have_no_false_gap()
    {
        using var f = new Fake();
        f.Add("a"); f.Clock.Advance(TimeSpan.FromMilliseconds(200));
        f.Add("b", priority: "urgent"); f.Clock.Advance(TimeSpan.FromMilliseconds(200));
        f.Add("owner", DeliveryClass.Owner);
        for (var i = 0; i < 3; i++) { Assert.Equal(LaneResult.HandedOff, await f.Next()); }
        Assert.Equal(new[] { "owner", "a", "b" }, f.Sent.Select(h => h.Id));
        Assert.Equal(new[] { "u1", "q1", "q2" }, f.Sent.Select(h => h.Seq));
        Assert.Equal(new[] { "urgent", "normal", "normal" }, f.Sent.Select(h => h.Priority));
        Assert.DoesNotContain(f.Notices, n => n.Reason.Contains("gap", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Fyi_backlog_keeps_every_message_but_never_delays_owner()
    {
        using var f = new Fake();
        for (var i = 0; i < 200; i++) { Assert.True(f.Add("f" + i, priority: "fyi")); }
        f.Add("owner", DeliveryClass.Owner);
        await f.Next(); await f.Next();
        Assert.Equal(new[] { "owner", "f0" }, f.Sent.Select(h => h.Id));
        Assert.DoesNotContain(f.Records, r => r.State == "dropped");
        Assert.Empty(f.Notices);
    }

    [Fact]
    public async Task Owner_overtakes_system_without_demotion_or_capacity_refusal()
    {
        using var f = new Fake();
        f.Add("s0", DeliveryClass.System); f.Add("s1", DeliveryClass.System);
        for (var i = 0; i < 8; i++) { f.Add("o" + i, DeliveryClass.Owner); }
        Assert.True(f.Add("system-full", DeliveryClass.System));
        Assert.True(f.Add("o8", DeliveryClass.Owner));
        Assert.Equal(DeliveryState.Enqueued, f.Journal.State("target", "s1"));
        Assert.True(f.Add("o9", DeliveryClass.Owner));
        Assert.True(f.Add("o10", DeliveryClass.Owner));
        Assert.Empty(f.Notices);
        for (var i = 0; i < 14; i++) { await f.Next(); }
        Assert.Equal(new[] { "o0", "o1", "o2", "o3", "o4", "o5", "o6", "o7", "o8", "o9", "o10", "s0", "s1", "system-full" },
            f.Sent.Select(h => h.Id));
    }

    [Fact]
    public async Task Normal_and_fyi_offers_after_fifty_items_keep_FIFO_and_dedupe()
    {
        using var f = new Fake();
        for (var i = 0; i < 50; i++) { Assert.True(f.Add("n" + i)); }
        Assert.True(f.Add("new"));
        Assert.True(f.Add("new-fyi", priority: "fyi"));
        Assert.True(f.Add("new"));
        Assert.Equal(52, f.Records.Count(r => r.State == "enqueued"));
        Assert.Empty(f.Notices);
        await f.Next(); Assert.Equal("n0", Assert.Single(f.Sent).Id);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(false, true)]
    [InlineData(true, null)]
    [InlineData(true, false)]
    public async Task Queueable_waits_without_reservation_when_box_or_idle_is_unsafe(bool? idle, bool? empty)
    {
        using var f = new Fake { Screen = (idle, empty) };
        f.Add("a");
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Empty(f.Sent);
        Assert.DoesNotContain(f.Records, r => r.State == "handoff");
    }

    [Fact]
    public async Task Flushed_handoff_survives_kill_before_keys_and_resumes_each_session_lane()
    {
        using var f = new Fake();
        f.Add("old"); f.Sending = () => throw new IOException("killed");
        await Assert.ThrowsAsync<IOException>(() => f.Next());
        Assert.Empty(f.Sent);
        Assert.Contains(f.Records, r => r.State == "handoff" && r.Header.Seq == "q1");
        using var restarted = new Fake(f.Records);
        restarted.Add("new"); restarted.Add("owner", DeliveryClass.Owner);
        restarted.Add("other", session: "other");
        await restarted.Next(); await restarted.Next(); await restarted.Next("other");
        Assert.Equal(new[] { "u1", "q2", "q1" }, restarted.Sent.Select(h => h.Seq));
    }

    [Fact]
    public async Task Shared_delivery_gate_serializes_and_owner_overtakes_waiting_queue()
    {
        using var f = new Fake();
        f.Add("a");
        await f.Gate.WaitToTypeAsync();
        var waiting = f.Next();
        f.Add("owner", DeliveryClass.Owner);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Empty(f.Sent);
        f.Gate.DoneTyping();
        Assert.Equal(LaneResult.HandedOff, await waiting);
        Assert.Equal("owner", Assert.Single(f.Sent).Id);
    }

    [Fact]
    public async Task Failed_handoff_flush_sends_no_keys()
    {
        using var f = new Fake();
        f.Add("a"); f.FailWrite = true;
        await Assert.ThrowsAsync<IOException>(() => f.Next());
        Assert.Empty(f.Sent);
    }

    [Fact]
    public async Task Owner_enters_backlogged_lanes_without_dropping_displaced_system()
    {
        using var f = new Fake();
        for (var i = 0; i < 50; i++) { f.Add("n" + i); }
        for (var i = 0; i < 10; i++) { f.Add("s" + i, DeliveryClass.System); }
        Assert.True(f.Add("owner", DeliveryClass.Owner));
        Assert.DoesNotContain(f.Records, r => r.State is "dropped" or "demoted");
        Assert.Empty(f.Notices);
        f.Screen = (false, true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal("owner", Assert.Single(f.Sent).Id);
        f.Screen = (true, true);
        for (var i = 0; i < 11; i++) { await f.Next(); }
        Assert.Equal("n0", f.Sent[^1].Id);
        Assert.Contains(f.Sent, h => h.Id == "s9");
    }

    [Fact]
    public async Task Urgent_waits_for_unknown_idle_or_occupied_box_and_post_key_failure_never_retries()
    {
        using var f = new Fake();
        f.Add("owner", DeliveryClass.Owner);
        f.Screen = (null, true); Assert.Equal(LaneResult.Waiting, await f.Next());
        f.Screen = (true, false); Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Empty(f.Sent);
        f.Screen = (true, true); f.Sending = () => { f.FailWrite = true; return Task.CompletedTask; };
        Assert.Equal(LaneResult.Unconfirmed, await f.Next());
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Single(f.Sent);
        Assert.Contains(f.Notices, n => n.Reason.Contains("unconfirmed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Failed_priority_append_latches_the_scheduler_and_gate_even_after_storage_recovers()
    {
        using var f = new Fake(dispatch: true); f.Grant();
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("user", Owner: true), "owner", () => true);
        f.FailWrite = true;
        Assert.Throws<IOException>(() => f.Urgent(Guid.NewGuid()));
        f.FailWrite = false;
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Empty(f.Sent);
        Assert.Null(f.Gate.TryExclude(TimeSpan.FromSeconds(5), out var blocker));
        Assert.Equal(DeliveryGate.Blocker.JournalUncertain, blocker);
    }

    [Fact]
    public async Task Failed_expiry_append_in_the_final_fence_latches_the_gate_and_refuses_lifecycle_exclusion()
    {
        using var f = new Fake(dispatch: true); f.Grant();
        f.Urgent(Guid.NewGuid());
        await f.Gate.WaitToTypeAsync();
        var waiting = f.Next();
        f.Clock.Advance(TimeSpan.FromHours(3)); f.FailWrite = true;
        f.Gate.DoneTyping();
        await Assert.ThrowsAsync<IOException>(() => waiting);
        f.FailWrite = false;
        Assert.Empty(f.Sent);
        Assert.Null(f.Gate.TryExclude(TimeSpan.FromSeconds(5), out var blocker));
        Assert.Equal(DeliveryGate.Blocker.JournalUncertain, blocker);
    }

    [Fact]
    public async Task Backwards_clock_refusal_is_not_journal_uncertainty()
    {
        using var f = new Fake(dispatch: true); var cap = f.Grant();
        f.Journal.RevokePriority(cap.Id, Person, Receiver, () => true, f.Clock.GetUtcNow().AddMinutes(1));
        Assert.Throws<InvalidOperationException>(() => f.Urgent(Guid.NewGuid()));
        f.Screen = (true, true);
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("user", Owner: true), "owner", () => true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        using var exclusion = f.Gate.TryExclude(TimeSpan.FromSeconds(5), out _);
        Assert.NotNull(exclusion);
    }

    [Fact]
    public void Owner_backlog_does_not_demote_a_granted_agent_or_system_item()
    {
        using var f = new Fake(dispatch: true); f.Grant();
        for (var i = 0; i < 8; i++) { f.Scheduler.Offer(Guid.NewGuid(), "target", new("user", Owner: true), "owner", () => true); }
        var agent = Guid.NewGuid(); f.Urgent(agent);
        Assert.True(f.Add("sys", DeliveryClass.System));
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("user", Owner: true), "owner", () => true);
        Assert.DoesNotContain(f.Records, r => r.State == "demoted");
    }

    [Fact]
    public async Task Lapsed_urgent_stays_queued_after_fifty_items_without_evicting_fyi()
    {
        using var f = new Fake(dispatch: true); var cap = f.Grant();
        f.Add("fyi", priority: "fyi");
        for (var i = 0; i < 49; i++) { f.Add("n" + i); }
        var id = Guid.NewGuid(); f.Urgent(id);
        f.Journal.RevokePriority(cap.Id, Person, Receiver, () => true, f.Clock.GetUtcNow());
        f.Screen = (false, true);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.DoesNotContain(f.Records, r => r.State == "dropped" && r.Header.Id == id.ToString());
        Assert.DoesNotContain(f.Records, r => r.State == "dropped");
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(id, "target", new("agent")).State);
    }

    [Fact]
    public async Task Query_keeps_a_runtime_demotion_after_handoff_and_beside_a_transport_reason()
    {
        using var f = new Fake(dispatch: true) { DispatchResult = new(AnswerOutcome.Unconfirmed, "typed unknown") };
        var cap = f.Grant(); var id = Guid.NewGuid(); f.Urgent(id);
        f.Journal.RevokePriority(cap.Id, Person, Receiver, () => true, f.Clock.GetUtcNow());
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Equal(LaneResult.Unconfirmed, await f.Next());
        var status = f.Scheduler.Query(id, "target", new("agent"));
        Assert.Equal(DeliveryOfferState.Unconfirmed, status.State);
        Assert.Contains("priority no longer current", status.Reason);
        Assert.Contains("typed unknown", status.Reason);
    }

    [Fact]
    public async Task Query_keeps_an_admission_demotion_beside_a_transport_reason()
    {
        using var f = new Fake(dispatch: true) { DispatchResult = new(AnswerOutcome.Unconfirmed, "typed unknown") };
        var id = Guid.NewGuid(); f.Urgent(id);
        Assert.Equal(LaneResult.Unconfirmed, await f.Next());
        var status = f.Scheduler.Query(id, "target", new("agent"));
        Assert.Contains("no-capability", status.Reason);
        Assert.Contains("typed unknown", status.Reason);
    }
}