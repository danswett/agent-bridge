using System.Text;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.AgentReplies;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// OPUS-MESSAGING-RELIABILITY item 1: within one safe point a typed delivery ends recorded (delivered), proven not typed
// (still queued), or typed-unconfirmed with the lane parked and visible - never silently unconfirmed.
public sealed class TypedDeliveryContractTests
{
    const string Body = "see #5301 for the lane handoff";
    static readonly ComposerFault[] Shared = [ComposerFault.None, ComposerFault.EnterSwallowed, ComposerFault.ScreenChangePartway,
        ComposerFault.ForeignParagraph, ComposerFault.UnreadableScreen];

    // Cases main fails today (a dim suggestion read as a draft in a Claude session the host did not start). They assert only
    // the floor main meets; items 3/4 move each to Meets as it is fixed. A Copilot Enter written but not taken met it in 4a
    // (#5977); Claude/Codex handoffs with no resume of their own park typed-unconfirmed since item 3. Copilot sends the agent
    // recorded behind a parked lane end delivered since #6110.
    static readonly (AgentKind, ComposerFault)[] Red =
    [
        (AgentKind.Claude, ComposerFault.AdoptedDimSuggestion),
    ];

    static IEnumerable<(AgentKind Agent, ComposerFault Fault)> Cases() =>
        new[] { AgentKind.Copilot, AgentKind.Claude, AgentKind.Codex }.SelectMany(a => Shared.Select(f => (a, f)))
            .Append((AgentKind.Copilot, ComposerFault.PickerOpen)).Append((AgentKind.Claude, ComposerFault.DimSuggestion))
            .Append((AgentKind.Claude, ComposerFault.AdoptedDimSuggestion))
            .Append((AgentKind.Claude, ComposerFault.StaleIdleTurn)).Append((AgentKind.Codex, ComposerFault.StaleIdleTurn));

    public static TheoryData<AgentKind, ComposerFault> Meets() => Data(c => !Red.Contains(c));
    public static TheoryData<AgentKind, ComposerFault> RedOnMain() => Data(Red.Contains);

    static TheoryData<AgentKind, ComposerFault> Data(Func<(AgentKind, ComposerFault), bool> keep)
    {
        var data = new TheoryData<AgentKind, ComposerFault>();
        foreach (var (agent, fault) in Cases().Where(c => keep(c))) { data.Add(agent, fault); }
        return data;
    }

    [Theory]
    [MemberData(nameof(Meets))]
    public async Task A_typed_delivery_ends_recorded_untyped_or_visibly_parked_within_one_safe_point(AgentKind agent, ComposerFault fault)
    {
        var end = await DeliverAsync(agent, fault);
        end.AssertFloor();
        Assert.True(end.MeetsContract, end.ToString());
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task An_off_or_unwired_person_mailbox_preserves_the_recorded_typed_outcome_and_replay(bool wired)
    {
        using var fixture = new Fixture();
        var (id, transcript) = Session(fixture, AgentKind.Copilot);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        await using var clock = new PollClock();
        var console = new ComposerConsole(AgentKind.Copilot, transcript, ComposerFault.None);
        var replier = new ReplyService(new DeliveryGate(), source, fixture.Processes, console, console, console, new ReplyOptions
        {
            CopilotHome = fixture.CopilotHome,
            PlatformSupported = true,
            PreRead = false,
            ConfirmTimeout = TimeSpan.FromSeconds(2),
            PollInterval = TimeSpan.FromMilliseconds(25),
            Time = clock,
        })
        { Mailbox = wired ? new(_ => false, new DisabledMailbox()) : null };
        var request = new ReplyRequest { Id = id, Request = Guid.NewGuid().ToString("D"), Text = Body, IntentSource = () => ReplyIntent.Steer };
        var result = await replier.ReplyAsync(request, "person-device");

        Assert.Equal((AnswerOutcome.Delivered, ReplyKeyDisposition.MayHaveBeenSent), (result.Outcome, result.KeyDisposition));
        Assert.Equal(result, await replier.ReplyAsync(request, "person-device"));
        // Wired binds the body to the UUID even while OFF, so changed text is refused instead of replaying Delivered.
        Assert.Equal(wired ? AnswerOutcome.Refused : AnswerOutcome.Delivered, (await replier.ReplyAsync(request with { Text = "changed" }, "person-device")).Outcome);
        Assert.Equal(Body, Assert.Single(console.Recorded));
        Assert.Equal([SubmitKey.Enter], console.Submits);
        Assert.Empty(console.Box);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task An_aborted_update_or_restart_delivers_pending_words_once_without_resetting_a_typed_uncertain_outcome(bool restart)
    {
        using var fixture = new Fixture();
        var (id, transcript) = Session(fixture, AgentKind.Copilot);
        var (uncertainId, uncertainTranscript) = Session(fixture, AgentKind.Claude);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        await using var clock = new PollClock();
        var console = new ComposerConsole(AgentKind.Copilot, transcript, ComposerFault.None);
        var uncertainConsole = new ComposerConsole(AgentKind.Claude, uncertainTranscript, ComposerFault.UnreadableScreen);
        var gate = new DeliveryGate(fixture.Time);
        ReplyService Replier(ComposerConsole target) => new(gate, source, fixture.Processes, target, target, target, new ReplyOptions
        {
            CopilotHome = fixture.CopilotHome,
            PlatformSupported = true,
            PreRead = true,
            ConfirmTimeout = TimeSpan.FromSeconds(2),
            PollInterval = TimeSpan.FromMilliseconds(25),
            SubmitAfter = TimeSpan.FromMilliseconds(200),
            Time = clock,
        });
        var replier = Replier(console);
        var uncertainReplier = Replier(uncertainConsole);
        var idle = true;
        using var lane = new LaneComposition(() => new AgentMessagingSettings { LaneDelivery = true }, () => true, gate, replier,
            new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((idle, true)), fixture.Time)
            { Adapter = target => target == id ? AgentKind.Copilot : AgentKind.Claude }, "unused", _ => { }, fixture.Time,
            () => new(new byte[32], _ => { }, _ => { }, time: fixture.Time), () => new(new byte[32], _ => { }, _ => { }));
        await using var pump = new DeliveryDispatchPump(lane, source, _ => { });
        var sender = new DeliverySender("agent");
        var uncertain = Guid.NewGuid();
        Assert.Equal(DeliveryOfferState.Pending, lane.Offer(uncertain, uncertainId, sender, Body, () => true,
            dispatch: (request, ct) => uncertainReplier.ReplyAsync(request, cancellationToken: ct)).State);
        await pump.WhenIdleAsync();
        var parked = lane.Status(uncertain, uncertainId, sender);
        Assert.Equal(DeliveryOfferState.Unconfirmed, parked!.State);
        Assert.NotEmpty(uncertainConsole.HostTyped);
        idle = false;
        var pending = Guid.NewGuid();
        Assert.Equal(DeliveryOfferState.Pending, lane.Offer(pending, id, sender, Body, () => true).State);
        await pump.WhenIdleAsync();
        Assert.Empty(console.HostTyped);
        var stops = new PlannedStops(gate, TimeSpan.FromSeconds(5), _ => { })
        { StopHeld = pump.BeginStop, StopAborted = pump.AbortStop };
        if (restart)
        {
            Assert.Throws<IOException>(() => stops.TryCommitRestart(stops.RestartToken(),
                () => { idle = true; throw new IOException("fake restart handover"); }));
        }
        else
        {
            using var lease = await stops.PrepareStopAsync();
            Assert.NotNull(lease);
            idle = true;
        }
        await pump.WhenIdleAsync();
        var delivered = lane.Status(pending, id, sender);
        Assert.Equal(DeliveryOfferState.Delivered, delivered!.State);
        Assert.Equal(parked, lane.Status(uncertain, uncertainId, sender));
        pump.BeginStop(); pump.AbortStop(); pump.AbortStop(); pump.Wake(id);
        fixture.Time.Advance(TimeSpan.FromMinutes(1));
        await pump.WhenIdleAsync();
        Assert.Equal(delivered, lane.Offer(pending, id, sender, Body, () => true));
        Assert.Equal(parked, lane.Offer(uncertain, uncertainId, sender, Body, () => true));
        await pump.WhenIdleAsync();
        Assert.Contains(Body, Assert.Single(console.Recorded), StringComparison.Ordinal);
        Assert.Equal([SubmitKey.Enter], console.Submits);
        Assert.Empty(console.Box);
        Assert.Empty(uncertainConsole.Recorded);
        Assert.Empty(uncertainConsole.Submits);
    }

    sealed class DisabledMailbox : IReplyMailboxSubmit
    {
        public ReplyResult? Find(ReplyRequest request, string peer) => null;
        public ReplyResult Submit(ReplyRequest request, string peer, SessionProcess incarnation) =>
            throw new InvalidOperationException("a disabled mailbox must not accept a typed reply");
    }

    // Red cases still run their floor, and fail loudly once a fix makes them meet the full contract, so the fix must move
    // the case to Meets (where a later regression is caught) instead of leaving it asserting only the floor.
    [Theory]
    [MemberData(nameof(RedOnMain))]
    [Trait("Contract", "RedOnMain")]
    public async Task Red_on_main_a_typed_delivery_is_at_least_never_silently_lost(AgentKind agent, ComposerFault fault)
    {
        var end = await DeliverAsync(agent, fault);
        end.AssertFloor();
        Assert.False(end.MeetsContract, $"now meets the full contract; move it from Red to Meets: {end}");
    }

    // Fable's strand causes 2 and 3 (#8003 cursor): with the worker's cursor, a suggestion in an adopted Claude box is read
    // empty (the caret is on the box's first cell) and delivered; a lone space the trim hid is read as typed and kept, so the
    // agent message is never typed after it. Without a cursor both keep main's reading, strand included.
    [Theory, InlineData(true), InlineData(false)]
    public async Task A_Claude_cursor_tells_a_suggestion_from_typed_words(bool cursor)
    {
        var hint = await DeliverAsync(AgentKind.Claude, ComposerFault.AdoptedDimSuggestion, setup: c => c.ReportsCursor = cursor);
        hint.AssertFloor();
        Assert.Equal(cursor, hint.MeetsContract);

        var space = await DeliverAsync(AgentKind.Claude, ComposerFault.None, setup: c => { c.ReportsCursor = cursor; c.Draft(" "); });
        space.AssertFloor();
        Assert.Equal(cursor, space.NothingTyped);
        // Main's strand: typed after the space, the message is left in the box unrecorded.
        Assert.Equal(cursor, space.Box == " ");
        Assert.Equal(cursor, !space.Box.Contains("[ab:", StringComparison.Ordinal));
    }

    // #8328 review (P1): a person's one-row draft with the caret moved Home puts the cursor where an empty box's sits. Words that
    // are not Claude's own hint are still the person's: nothing is typed into them, and the draft is left as it was.
    [Fact]
    public async Task A_Claude_draft_with_the_caret_at_Home_is_never_typed_into()
    {
        var draft = await DeliverAsync(AgentKind.Claude, ComposerFault.None,
            setup: c => { c.ReportsCursor = true; c.CaretHome = true; c.Draft("private draft"); });
        draft.AssertFloor();
        Assert.True(draft.NothingTyped);
        Assert.Equal("private draft", draft.Box);
    }

    // #5895: damaged mailbox history refuses a typed agent message by name before anything is typed, queued or latched,
    // and owner words still deliver. Main refused both as a journal failure that latched the lane uncertain.
    [Theory]
    [InlineData(AgentKind.Copilot)]
    [InlineData(AgentKind.Claude)]
    [InlineData(AgentKind.Codex)]
    public async Task Damaged_mailbox_history_refuses_a_typed_agent_message_by_name_and_owner_words_still_deliver(AgentKind agent)
    {
        var refused = await DeliverAsync(agent, ComposerFault.None, DamagedHistory());
        Assert.Equal((DeliveryOfferState.Refused, "mailbox-damaged"), (refused.Offered.State, refused.Offered.Code));
        Assert.True(refused is { Recorded: false, Saved: false, Typed: false, Pending: false, Uncertain: false }, refused.ToString());
        var owner = await DeliverAsync(agent, ComposerFault.None, DamagedHistory(), new DeliverySender("person", Owner: true));
        owner.AssertFloor();
        Assert.True(owner.MeetsContract && !owner.Uncertain, owner.ToString());
    }

    // #6110: Copilot CLI 1.0.122 scrolls input past max(3, (height - 4) / 2) wrapped lines out of reach; main typed this and parked it.
    [Fact]
    public async Task A_message_over_the_Copilot_line_cap_is_refused_by_name_before_any_key()
    {
        var end = await DeliverAsync(AgentKind.Copilot, ComposerFault.None, body: string.Join(" ", Enumerable.Repeat("lane", 320)));
        Assert.True(end is { State: DeliveryOfferState.Refused, Code: "tooLargeToVerify", Typed: false, Pending: false, Uncertain: false }, end.ToString());
    }

    // #6110: Copilot draws a paste over several frames. Main read the box once, half drawn, and sent no Enter.
    [Fact]
    public async Task A_box_still_drawing_the_words_is_submitted_within_one_safe_point()
    {
        var end = await DeliverAsync(AgentKind.Copilot, ComposerFault.None, setup: c => c.Lag = 3);
        Assert.True(end.MeetsContract && !end.Results.Contains(','), end.ToString());
    }

    // Every lane handoff opens with its [ab:from=...|id=...] header, one word longer than a row. CLI 1.0.127's plain box cuts it one
    // cell short of the rule's columns; main read that as not the reply's words, sent no Enter and parked the lane composer-unverified.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_header_longer_than_a_row_is_submitted_as_the_box_cuts_it(bool frame)
    {
        var end = await DeliverAsync(AgentKind.Copilot, ComposerFault.None, frame: frame);
        Assert.True(end.MeetsContract && end.Recorded && !end.Results.Contains(','), end.ToString());
    }

    [Fact]
    public async Task A_relay_offer_during_a_question_waits_then_records_one_typed_delivery_without_launch_records()
    {
        using var fixture = new Fixture();
        var (id, transcript) = Session(fixture, AgentKind.Copilot);
        Fixture.Append(transcript, Copilot.Event("permission.requested",
            new { requestId = "q", permissionRequest = new { kind = "shell" } }, 4));
        await using var source = fixture.Source();
        await source.RefreshAsync();
        Assert.NotNull(source.Get(id)!.Question);
        await using var clock = new PollClock();
        var console = new ComposerConsole(AgentKind.Copilot, transcript, ComposerFault.None);
        var gate = new DeliveryGate();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console, new ReplyOptions
        {
            CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = false,
            ConfirmTimeout = TimeSpan.FromSeconds(2), PollInterval = TimeSpan.FromMilliseconds(25), Time = clock,
        });
        var screens = LaneScreens.Create(source, console, fixture.Time);
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { }, time: fixture.Time);
        var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get, (_, _, _) => throw new InvalidOperationException(),
            _ => { }, fixture.Time) { Dispatch = (request, ct) => replier.ReplyAsync(request, cancellationToken: ct), BatchDispatch = true };
        var request = Guid.NewGuid();
        var sender = new DeliverySender("agent:sender");
        var item = new DeliveryQueueItem(request, id, id, sender, Body, "acct", source.ProcessOf(id)!, fixture.Time.GetUtcNow()) { Relay = true };
        var drain = LiteComposition.RecoveryFence(source, _ => () => false, () => "acct", _ => true)(item);
        var admission = LiteComposition.RecoveryFence(source, _ => () => false, () => "acct", _ => true, admission: true)(item);
        Assert.Equal(DeliveryOfferState.Pending, scheduler.Offer(request, id, sender, Body, drain.Current,
            revoked: drain.Revoked, admissionCurrent: admission.Current).State);
        await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(id));
        Assert.Empty(console.HostTyped);
        Assert.True(scheduler.HasPending(id));
        Fixture.Append(transcript, Copilot.PermissionDone("q", "c1", "approved", 5), Copilot.TurnEnd(6));
        await source.RefreshAsync();
        await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(id));
        Assert.Equal(DeliveryOfferState.Delivered, scheduler.Query(request, id, sender).State);
        Assert.Equal(DeliveryOfferState.Delivered, scheduler.Offer(request, id, sender, Body, () => false).State);
        Assert.Contains(Body, Assert.Single(console.Recorded), StringComparison.Ordinal);
        Assert.Equal([SubmitKey.Enter], console.Submits);
        Assert.False(scheduler.HasPending(id));
    }

    // #6110: a recovery look at a box still being redrawn keeps the words for the next safe point; main gave them up there.
    [Fact]
    public async Task A_recovery_look_at_a_half_drawn_box_keeps_ownership()
    {
        var reads = 2; var end = await DeliverAsync(AgentKind.Copilot, ComposerFault.ScreenChangePartway, settled: c => { c.Redraw(reads); reads = 0; }, passes: 4, between: AgentBridge.Host.Delivery.ReplyService.SettleTime);
        Assert.True(end.MeetsContract && end.Recorded, end.ToString());
    }

    // #6154, agentMessaging.copilotBusyQueue on: a lane message to a WORKING Copilot is queued with Ctrl+Q, once, and is delivered
    // only by its own words recorded as queued; it never steers the turn with Enter, and a paragraph the person adds to the box
    // after the paste is never submitted. An idle Copilot still takes Enter. Main had no busy key: it waited, typing nothing.
    [Theory]
    [InlineData(true, ComposerFault.None)]
    [InlineData(true, ComposerFault.ForeignParagraph)]
    [InlineData(false, ComposerFault.None)]
    public async Task With_the_busy_queue_on_a_working_Copilot_is_sent_ctrl_q_once_with_its_own_words_and_an_idle_one_enter(bool working, ComposerFault fault)
    {
        using var busyQueue = QueueSubmitPolicy.UseBusyQueue(true);
        ComposerConsole? console = null;
        var end = await DeliverAsync(AgentKind.Copilot, fault, setup: c => { console = c; if (working) { c.Work(); } });
        end.AssertFloor();
        Assert.True(end.MeetsContract, end.ToString());
        if (fault == ComposerFault.ForeignParagraph)
        {
            Assert.True(console!.Submits.Count == 0 && console.Recorded.Count == 0 && end.State != DeliveryOfferState.Delivered, end.ToString());
            return;
        }
        Assert.Equal([working ? SubmitKey.Queue : SubmitKey.Enter], console!.Submits);
        Assert.Equal(console.HostTyped, Assert.Single(console.Recorded));
        Assert.True(end.Recorded && end.State == DeliveryOfferState.Delivered && !end.Results.Contains(','), end.ToString());
    }

    // #6805, owner Dec 11 (copilotBusyQueue off): the person's normal message to a working Copilot is enqueued at once with Ctrl+Q,
    // also when the turn starts during the paste, and is submitted once (the turn ending after it never adds a second key). Agent
    // mail still waits untyped, and an open question card is never typed over or answered: nothing is typed and the send waits.
    [Theory]
    [InlineData("busy")]
    [InlineData("turn-starts-in-paste")]
    [InlineData("agent")]
    [InlineData("question")]
    public async Task An_owner_message_to_a_working_Copilot_is_queued_at_once_with_the_setting_off(string mode)
    {
        ComposerConsole? console = null;
        var end = await DeliverAsync(AgentKind.Copilot, mode == "turn-starts-in-paste" ? ComposerFault.ScreenChangePartway : ComposerFault.None,
            from: new DeliverySender("person", Owner: mode != "agent"), passes: mode is "agent" or "question" ? 1 : 3, priority: new DeliveryPriorityRequest(),
            setup: c => { console = c; if (mode != "turn-starts-in-paste") { c.Work(); } if (mode == "question") { c.Ask(); } });
        end.AssertFloor();
        if (mode is "agent" or "question")
        {
            Assert.True(end.NothingTyped && console!.Submits.Count == 0, end.ToString());
            return;
        }
        Assert.Equal([SubmitKey.Queue], console!.Submits);
        Assert.Equal(console.HostTyped, Assert.Single(console.Recorded));
        Assert.True(end.Recorded && end.State == DeliveryOfferState.Delivered && !end.Parked, end.ToString());
    }

    // One mailbox acceptance whose MAC no longer matches (its class rewritten), replayed as journal history: damage is host-wide.
    static DeliveryJournalRecord[] DamagedHistory()
    {
        var lines = new List<byte[]>();
        var at = DateTimeOffset.UtcNow;
        using (var clean = new DeliveryJournal(new byte[32], lines.Add, _ => { }))
        { clean.Mailboxed(new(Guid.NewGuid(), "elsewhere", "elsewhere", new("peer"), "words", "account", new(42, at.AddHours(-1)), at), "agent", "normal", 5); }
        return [.. lines.Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(
            Encoding.UTF8.GetString(l).Replace("\"agent\"", "\"owner\""), ProtocolJson.Options)!)];
    }

    // #3973 (busy sends to Claude, #3856): a relay send held in Claude's own queue is recorded delivered only by a root-typed user entry
    // carrying its own framed words, and only once. An assistant quoting the frame (its tool input even holding {"type":"user"}) or the
    // person's own words naming the request id are not delivery: either one freed the slot for a second send while the first was queued.
    [Fact]
    public async Task A_held_Claude_relay_send_is_recorded_delivered_exactly_once_by_its_own_root_typed_user_entry_and_never_by_a_quotation()
    {
        var path = Path.Combine(Path.GetTempPath(), "typed-busy-claude-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            var request = Guid.NewGuid().ToString("D");
            var frame = LiteDeliver.Frame(new AgentPrincipal("SENDER", "add", "sess-9", "inst", "cred", "copilot", "launcher"), request, Body);
            void Append(params object[] rows) => File.AppendAllText(path, string.Concat(rows.Select(r => JsonSerializer.Serialize(r) + "\n")));
            var taken = new { type = "user", promptSource = "queued", message = new { role = "user", content = frame } };
            Append(new { type = "user", message = new { role = "user", content = "plan it" } });
            var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-23T10:00:00Z"));
            var since = clock.GetUtcNow();
            var store = new BusyQueueStore(clock);
            Assert.Equal(BusyQueueStore.Begin.Started, store.TryBegin(request, "agent:SENDER/sess-9", "claude-1"));
            store.Track(request, path, new FileInfo(path).Length);
            store.KeysWent(request);
            store.Settle(request, BusyQueueStore.Queued, null, held: true);
            Append(new { type = "queue-operation", operation = "enqueue", timestamp = "2026-11-23T10:00:01.000Z", content = frame },
                new { type = "assistant", message = new { role = "assistant", content = new object[] { new { type = "text", text = frame }, new { type = "tool_use", input = new { type = "user" } } } } },
                new { type = "user", message = new { role = "user", content = $"what was request {request} about?" } });

            // The watcher's first read is synchronous: only the quotation and the person's words are there, so nothing is recorded.
            var watch = new BusyQueueWatcher(store, clock).WatchAsync(request);
            Assert.False(watch.IsCompleted);
            Assert.Equal((BusyQueueStore.Queued, true), (store.Get(request)!.State, store.Get(request)!.Held));
            Assert.True(store.SlotHeld("claude-1"));
            Assert.True(ClaudeQueue.Unconsumed(path, since));   // a restarted host derives the same held slot

            Append(taken);
            clock.Advance(BusyQueueWatcher.Poll);
            await watch.WaitAsync(TimeSpan.FromSeconds(30));
            var delivered = Assert.Single(store.Records());
            Assert.Equal((BusyQueueStore.Delivered, false), (delivered.State, delivered.Held));
            Assert.False(store.SlotHeld("claude-1"));
            Assert.False(ClaudeQueue.Unconsumed(path, since));

            // Exactly once: the same frame taken again changes nothing, and the freed slot admits the next send.
            Append(taken);
            await new BusyQueueWatcher(store, clock).WatchAsync(request);
            Assert.Equal(delivered, Assert.Single(store.Records()));
            Assert.Equal(BusyQueueStore.Begin.Started, store.TryBegin(Guid.NewGuid().ToString("D"), "agent:SENDER/sess-9", "claude-1"));
        }
        finally { File.Delete(path); }
    }

    // #5839: the verified sender owns a remembered outcome. LiteDeliver handed the replier no sender, so another host reusing
    // the request ID at the same idle target was told the first sender's Delivered and its own words were never typed.
    [Fact]
    public async Task Another_verified_sender_reusing_a_request_id_is_never_told_the_first_senders_delivery()
    {
        using var fixture = new Fixture();
        var (id, transcript) = Session(fixture, AgentKind.Claude);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        await using var clock = new PollClock();
        var console = new ComposerConsole(AgentKind.Claude, transcript, ComposerFault.None);
        var replier = new ReplyService(new DeliveryGate(), source, fixture.Processes, console, console, console,         new ReplyOptions { CopilotHome = fixture.CopilotHome,
                    PlatformSupported = true, PreRead = true, ConfirmTimeout = TimeSpan.FromSeconds(2), PollInterval = TimeSpan.FromMilliseconds(25), SubmitAfter = TimeSpan.FromMilliseconds(200), Time = clock });
        var launches = new LiteLaunchLog(source.ProcessOf);
        launches.Launched(id, new LaunchedWith { Agent = "claude", Permissions = LaunchProtocol.AllowAll });
        var deliver = new LiteDeliver([new AllowlistedAllTargetsGate(launches, () => new AgentMessagingSettings
            { Remote = AgentMessagingSettings.OwnAccount, AllowAllTargets = true, AllowAllTargetSessions = [id] })], source, replier, console, _ => { },
            fixture.Time, _ => () => true, () => "acct");
        var request = Guid.NewGuid().ToString("D");
        Task<LiteDelivery> From(string machine, string text) => deliver.DeliverAsync(new(new EnvelopeBody(request, "acct", "g", [],
            new AgentPrincipal(machine, "add", "sess-9", "inst", "cred", "copilot", "launcher"), new AgentChain("root", 0, null, 0, 1, []),
            new AgentProvenance(null, default, null), "message", new AgentTarget("acct", "HOST", id, null),
            EnvelopeBody.HashOf(Encoding.UTF8.GetBytes(text)), 0, 0), []), text, default);
        Assert.True((await From("SENDER", Body)).Typed);
        Assert.False((await From("OTHER", "other words")).Typed);
        Assert.True(Assert.Single(console.Recorded).Contains(Body) && !console.HostTyped.Contains("other words"), console.HostTyped);
    }

    [Theory]
    [InlineData(AgentKind.Claude, ComposerFault.None, false)]
    [InlineData(AgentKind.Claude, ComposerFault.ForeignParagraph, false)]
    [InlineData(AgentKind.Claude, ComposerFault.EnterSwallowed, false)]
    [InlineData(AgentKind.Claude, ComposerFault.SpaceEdit, false)]
    [InlineData(AgentKind.Claude, ComposerFault.BlankRow, false)]
    [InlineData(AgentKind.Claude, ComposerFault.IndentedContinuation, false)]
    [InlineData(AgentKind.Claude, ComposerFault.SameRowEdit, false)]
    [InlineData(AgentKind.Copilot, ComposerFault.None, false)]
    [InlineData(AgentKind.Copilot, ComposerFault.ForeignParagraph, false)]
    [InlineData(AgentKind.Copilot, ComposerFault.SameRowEdit, false)]
    [InlineData(AgentKind.Copilot, ComposerFault.SpaceEdit, false)]
    [InlineData(AgentKind.Copilot, ComposerFault.BlankRow, false)]
    [InlineData(AgentKind.Copilot, ComposerFault.IndentedContinuation, false)]
    [InlineData(AgentKind.Copilot, ComposerFault.EnterSwallowed, false)]
    [InlineData(AgentKind.Copilot, ComposerFault.None, true)]
    [InlineData(AgentKind.Copilot, ComposerFault.None, false, false, false)]
    [InlineData(AgentKind.Copilot, ComposerFault.None, false, false, true, "\n")]
    [InlineData(AgentKind.Copilot, ComposerFault.None, false, false, false, "\n\n")]
    [InlineData(AgentKind.Copilot, ComposerFault.None, false, false, false, "")]
    [InlineData(AgentKind.Copilot, ComposerFault.BlankRow, false, false, false)]
    [InlineData(AgentKind.Claude, ComposerFault.None, false, true)]
    [InlineData(AgentKind.Claude, ComposerFault.ForeignParagraph, false, true)]
    [InlineData(AgentKind.Claude, ComposerFault.BlankRow, false, true)]
    public async Task An_ask_mode_lite_launch_receives_a_message_once_with_only_its_own_words_and_never_submits_a_persons_draft(AgentKind agent, ComposerFault fault, bool oversized, bool busyQueue = false, bool frame = true, string? separator = null)
    {
        using var fixture = new Fixture();
        var (id, transcript) = Session(fixture, agent);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        await using var clock = new PollClock();
        var console = new ComposerConsole(agent, transcript, fault, frame ? null : new Dictionary<string, string?> { ["COPILOT_PROMPT_FRAME"] = "0" }, width: frame ? 300 : 100);
        var replier = new ReplyService(new DeliveryGate(), source, fixture.Processes, console, console, console, new ReplyOptions { CopilotHome = fixture.CopilotHome,
            PlatformSupported = true, PreRead = true, ConfirmTimeout = TimeSpan.FromSeconds(2), PollInterval = TimeSpan.FromMilliseconds(25), SubmitAfter = TimeSpan.FromMilliseconds(200), Time = clock });
        var launches = new LiteLaunchLog(source.ProcessOf);
        launches.Launched(id, new LaunchedWith { Agent = agent == AgentKind.Claude ? "claude" : "copilot", Permissions = LaunchProtocol.Ask });
        var deliver = new LiteDeliver([new AllowlistedAllTargetsGate(launches, () => new AgentMessagingSettings
            { Remote = AgentMessagingSettings.OwnAccount, AllowAllTargets = true, AllowAllTargetSessions = [id] })], source, replier, console, _ => { },
            fixture.Time, _ => () => true, () => "acct") { EmptyComposerOnly = LiteComposition.StrictComposer(launches),
            ClaudeBusyQueue = () => busyQueue, BusyStore = busyQueue ? new BusyQueueStore(fixture.Time) : null };
        var sender = new AgentPrincipal("SENDER", "add", "sess-9", "inst", "cred", "copilot", "launcher");
        Task<LiteDelivery> Send(string text, string request) => deliver.DeliverAsync(new(new EnvelopeBody(request, "acct", "g", [],
            sender, new AgentChain("root", 0, null, 0, 1, []),
            new AgentProvenance(null, default, null), "message", new AgentTarget("acct", "HOST", id, null),
            EnvelopeBody.HashOf(Encoding.UTF8.GetBytes(text)), 0, 0), []), text, default);
        console.Draft(ComposerConsole.Foreign);
        Assert.Equal(new LiteDelivery(false, LiteCodes.ComposerNotEmpty), await Send("drafted over", Guid.NewGuid().ToString("D")));
        Assert.True(console.Recorded.Count == 0 && console.HostTyped.Length == 0 && console.Box == ComposerConsole.Foreign, console.HostTyped);
        console.Draft("");
        var request = Guid.NewGuid().ToString("D");
        var message = separator == "" ? " \n\t" : separator is null ? Body : string.Join(separator, Enumerable.Repeat(Body, 6)) + separator;
        var sent = await Send(oversized ? new string('x', LiteDeliver.MaxChars) : message, request);
        if (oversized || separator == "")
        {
            Assert.Equal(new LiteDelivery(false, oversized ? "tooLargeToVerify" : LiteCodes.NotReplyTarget), sent);
            Assert.True(console.HostTyped.Length == 0 && !console.Submits.Any() && console.Recorded.Count == 0 && console.Box.Length == 0, console.Box);
            return;
        }
        Assert.NotEmpty(console.HostTyped);
        if (fault is ComposerFault.ForeignParagraph or ComposerFault.SameRowEdit or ComposerFault.SpaceEdit or ComposerFault.BlankRow or ComposerFault.IndentedContinuation)
        {
            Assert.True(console.Recorded.Count == 0 && !console.Submits.Any() && console.HostTyped != console.Box, console.Box);
            if (fault == ComposerFault.ForeignParagraph) { Assert.EndsWith(ComposerConsole.Foreign, console.Box, StringComparison.Ordinal); }
            Assert.Equal((false, LiteKind.Unconfirmed), (sent.Typed, sent.Outcome));
            return;
        }
        Assert.True(sent.Typed, $"{sent}; box={console.Box}; recorded={string.Join(" | ", console.Recorded)}");
        Assert.Equal(LiteDeliver.Frame(sender, request, separator is null ? Body : string.Join(" ", Enumerable.Repeat(Body, 6))), Assert.Single(console.Recorded));
        Assert.DoesNotContain("drafted over", console.HostTyped);
    }

    [Theory]
    [InlineData(AgentKind.Copilot, "stop")]
    [InlineData(AgentKind.Claude, "stop")]
    [InlineData(AgentKind.Copilot, "late-record")]
    [InlineData(AgentKind.Copilot, "multiline")]
    public async Task A_lane_off_lite_handoff_preserves_stop_admission_delayed_confirmation_and_collapsed_fit(AgentKind agent, string mode)
    {
        using var fixture = new Fixture();
        var (id, transcript) = Session(fixture, agent);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        await using var clock = new PollClock();
        var console = new ComposerConsole(agent, transcript, mode == "multiline" ? ComposerFault.None : ComposerFault.EnterSwallowed, width: 300);
        if (mode == "late-record") { console.LateRecord = record => clock.OnNextWait(record); }
        var gate = new DeliveryGate();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console, new ReplyOptions { CopilotHome = fixture.CopilotHome,
            PlatformSupported = true, PreRead = true, ConfirmTimeout = TimeSpan.FromSeconds(2), PollInterval = TimeSpan.FromMilliseconds(25), SubmitAfter = TimeSpan.FromMilliseconds(200), Time = clock });
        var deliver = new LiteDeliver([], source, replier, console, _ => { });
        var request = Guid.NewGuid().ToString("D");
        var body = mode == "multiline" ? string.Join("\n", Enumerable.Repeat("short line", 14)) : Body;
        var sender = new AgentPrincipal("SENDER", "add", "sess-9", "inst", "cred", "copilot", "launcher");
        var envelope = new VerifiedEnvelope(new EnvelopeBody(request, "acct", "g", [], sender, new AgentChain("root", 0, null, 0, 1, []),
            new AgentProvenance(null, default, null), "message", new AgentTarget("acct", "HOST", id, null),
            EnvelopeBody.HashOf(Encoding.UTF8.GetBytes(body)), 0, 0), []);
        Task<IDisposable?>? stopping = null;
        if (mode == "stop") { gate.AdmissionReleased = () => { gate.AdmissionReleased = null; stopping = gate.PrepareStopAsync(TimeSpan.FromSeconds(30)); }; }
        var tooLarge = false;
        var result = await deliver.ReplyAsAgentAsync(new ReplyRequest { Id = id, Request = request, Text = body, HandoffText = () => body, StillCurrent = () => true, RequireIdle = true },
            envelope, default, resume: mode != "multiline", tooLarge: mode == "multiline" ? () => tooLarge = true : null);
        Assert.False(tooLarge);
        using var stop = mode == "stop" ? await Assert.IsAssignableFrom<Task<IDisposable?>>(stopping).WaitAsync(TimeSpan.FromSeconds(30)) : null;
        Assert.Equal(mode == "stop", stop is not null);
        Assert.Equal(mode == "stop" ? AnswerOutcome.Unconfirmed : AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(mode == "stop" ? Array.Empty<string>() : [InjectableText.Collapse(LiteDeliver.Frame(sender, request, body))], console.Recorded);
        Assert.Equal(Enumerable.Repeat(SubmitKey.Enter, mode == "late-record" ? 2 : 1), console.Submits);
        Assert.Equal(mode == "stop" ? console.HostTyped : "", console.Box);
    }

    [Theory]
    [InlineData(AgentKind.Copilot)]
    [InlineData(AgentKind.Claude)]
    [InlineData(AgentKind.Codex)]
    public async Task A_recorded_typed_delivery_reports_its_original_terminal_time_on_lite_replay(AgentKind agent)
    {
        using var fixture = new Fixture();
        var (id, transcript) = Session(fixture, agent);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        await using var clock = new PollClock();
        var console = new ComposerConsole(agent, transcript, ComposerFault.None);
        var gate = new DeliveryGate();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console, new ReplyOptions
        {
            CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = agent != AgentKind.Copilot,
            ConfirmTimeout = TimeSpan.FromSeconds(2), PollInterval = TimeSpan.FromMilliseconds(25),
            SubmitAfter = TimeSpan.FromMilliseconds(200), Time = clock,
        });
        var screens = LaneScreens.Create(source, console, fixture.Time);
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { }, time: fixture.Time);
        var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get, (_, _, _) => throw new InvalidOperationException(),
            _ => { }, fixture.Time)
        { Dispatch = (request, ct) => replier.ReplyAsync(request, cancellationToken: ct), BatchDispatch = true, Adapter = _ => agent };
        var launches = new LiteLaunchLog(source.ProcessOf);
        launches.Launched(id, new LaunchedWith { Agent = agent.ToString().ToLowerInvariant(), Permissions = LaunchProtocol.AllowAll });
        var deliver = new LiteDeliver([new AllowlistedAllTargetsGate(launches, () => new AgentMessagingSettings
            { Remote = AgentMessagingSettings.OwnAccount, AllowAllTargets = true, AllowAllTargetSessions = [id] })],
            source, replier, console, _ => { }, fixture.Time, _ => () => true, () => "acct") { Lane = scheduler };
        var request = Guid.NewGuid().ToString("D");
        var envelope = new VerifiedEnvelope(new EnvelopeBody(request, "acct", "g", [],
            new AgentPrincipal("SENDER", "add", "sess-9", "inst", "cred", "copilot", "launcher"), new AgentChain("root", 0, null, 0, 1, []),
            new AgentProvenance(null, default, null), "message", new AgentTarget("acct", "HOST", id, null),
            EnvelopeBody.HashOf(Encoding.UTF8.GetBytes(Body)), 0, 0), []);
        var pending = await deliver.DeliverAsync(envelope, Body, default);
        Assert.Equal(LiteKind.Pending, pending.Outcome);
        Assert.Null(pending.At);
        fixture.Time.Advance(TimeSpan.FromSeconds(7));
        await screens.RefreshAsync(id);
        Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(id));
        var at = fixture.Time.GetUtcNow();
        Assert.Equal(at, journal.Terminal(Guid.Parse(request), id, new("SENDER/sess-9"))!.At);
        fixture.Time.Advance(TimeSpan.FromMinutes(1));
        var replay = await ((ILiteReplayQuery)deliver).QueryAsync(envelope, Body, default);
        Assert.True(replay.Typed);
        Assert.Equal(LiteKind.Delivered, replay.Outcome);
        Assert.Equal(at, replay.At);
        var reoffer = await deliver.DeliverAsync(envelope, Body, default);
        Assert.Equal(replay, reoffer);
        Assert.Contains(Body, Assert.Single(console.Recorded), StringComparison.Ordinal);
    }

    // Parked is the public lane error the PWA badges, separate from session status (#6566).
    // Noticed and State are what the sender is told. Neither reads the scheduler's private parked entry.
    sealed record End(AgentKind Agent, ComposerFault Fault, DeliveryOfferState State, bool Recorded, bool NothingTyped, bool Parked,
        bool Noticed, bool ForeignSubmitted, string Box, string Results, DeliveryOfferStatus Offered, bool Saved, bool Typed, bool Pending, bool Uncertain, string? Code = null, string? Reason = null, bool TakenBack = false, bool Reoffered = false)
    {
        // What main meets everywhere: nothing is reported delivered that the agent did not record, a person's text is never
        // submitted, and a typed send that is neither recorded nor parked at least tells someone it is unconfirmed, or, once
        // taken back out (#8504), that it was offered again.
        public void AssertFloor()
        {
            Assert.False(ForeignSubmitted, ToString());
            Assert.True(State != DeliveryOfferState.Delivered || Recorded, ToString());
            Assert.True(Recorded || NothingTyped || State == DeliveryOfferState.Unconfirmed && (Parked || Noticed || TakenBack && Reoffered), ToString());
        }

        bool Delivered => Recorded && State == DeliveryOfferState.Delivered && !Parked;

        // With no fault (and for a dim suggestion, the agent's own hint and not a draft) a healthy composer must deliver
        // within the safe point: staying queued with nothing typed is the original #4791 stall, not a pass. A send the
        // agent recorded must end fully delivered: a stale unconfirmed receipt invites a duplicate resend, and a parked
        // lane tells the person to clear a box that is already empty. Fixing only one of the two is not a pass. A stale idle
        // turn (#5922) clears by the next safe point, so the send must wait typing nothing and then deliver: typed into the turn,
        // it ends delivered only after an unconfirmed notice and a recovery Enter. A handoff cut off part way whose words the
        // host took back out (#8504) leaves an empty box and is offered again under a fresh id, which is as good as untyped.
        public bool MeetsContract => Fault == ComposerFault.StaleIdleTurn ? Delivered && !Noticed
            : Recorded || Fault is ComposerFault.None or ComposerFault.DimSuggestion or ComposerFault.AdoptedDimSuggestion
            ? Delivered : NothingTyped || Parked || TakenBack && Box.Length == 0 && Pending;
    }

    // #6814: the lane's authority lost as the worker attaches for the submit, after the words went and with the composer rows
    // unchanged. Main asked the fence only before the attach, so the Enter went and the agent recorded the send.
    [Theory]
    [InlineData(AgentKind.Claude)]
    [InlineData(AgentKind.Codex)]
    public async Task Authority_lost_at_the_workers_attach_stops_the_next_chunk_and_leaves_the_send_unconfirmed(AgentKind agent)
    {
        var current = true;
        var end = await DeliverAsync(agent, ComposerFault.None, current: () => current,
            setup: c => c.Attaching = send => { if (send.Submit != SubmitKey.None && c.HostTyped.Length > 0) { current = false; } });
        end.AssertFloor();
        Assert.True(end is { Typed: true, Recorded: false, State: DeliveryOfferState.Unconfirmed }, end.ToString());
    }

    // #6814 (Copilot review): lost as the worker attaches for the first text chunk, or for a later one, the chunk is not
    // typed and no submit key goes; Proceed, asked before the attach, still passed. Codex types its words as one chunk.
    // Lost part way, the reason says what went and never "nothing was typed".
    [Theory]
    [InlineData(AgentKind.Claude, true)]
    [InlineData(AgentKind.Codex, true)]
    [InlineData(AgentKind.Claude, false)]
    public async Task Authority_lost_at_the_attach_for_a_text_chunk_types_no_more_and_sends_no_submit(AgentKind agent, bool first)
    {
        var (current, hooked, typedBefore) = (true, false, (string?)null);
        ComposerConsole? console = null;
        var end = await DeliverAsync(agent, ComposerFault.None, current: () => current, setup: c => (console = c).Attaching = send =>
        {
            if (hooked || send.Text.Length == 0 || (c.HostTyped.Length == 0) != first) { return; }
            (current, hooked, typedBefore) = (false, true, c.HostTyped);
        });
        end.AssertFloor();
        Assert.True(hooked, end.ToString());
        Assert.Equal(typedBefore, console!.HostTyped);
        Assert.Empty(console.Submits);
        Assert.False(end.Recorded, end.ToString());
        if (first) { Assert.False(end.Typed, end.ToString()); }
        else { Assert.True(end is { Typed: true, State: DeliveryOfferState.Unconfirmed }, end.ToString()); Assert.True(end.Reason is { } why && !why.Contains("nothing was typed") && why.Contains("no longer proves the reserved text"), end.Reason); }
    }
    static async Task<End> DeliverAsync(AgentKind agent, ComposerFault fault, DeliveryJournalRecord[]? history = null, DeliverySender? from = null,
        string body = Body, Action<ComposerConsole>? setup = null, Action<ComposerConsole>? settled = null, int passes = 2, bool frame = true, TimeSpan? between = null, Func<bool>? current = null,
        DeliveryPriorityRequest? priority = null)
    {
        using var fixture = new Fixture();
        var (id, transcript) = Session(fixture, agent);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        await using var clock = new PollClock();
        // A session the host started has the environment LaunchService gives it; one it did not start has the person's own.
        var environment = fault == ComposerFault.AdoptedDimSuggestion ? null
            : AgentEnvironment.For(fixture.CopilotHome, fixture.ClaudeHome, fixture.CodexHome, claudeConfigDirExplicit: null);
        if (!frame) { environment = new Dictionary<string, string?>(environment ?? new Dictionary<string, string?>()) { ["COPILOT_PROMPT_FRAME"] = "0" }; }
        var console = new ComposerConsole(agent, transcript, fault, environment);
        setup?.Invoke(console);
        var gate = new DeliveryGate();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console, new ReplyOptions
        {
            CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = agent != AgentKind.Copilot,
            ConfirmTimeout = TimeSpan.FromSeconds(2), PollInterval = TimeSpan.FromMilliseconds(25),
            SubmitAfter = TimeSpan.FromMilliseconds(200), ImageWait = TimeSpan.FromMilliseconds(500), Time = clock,
        });
        var screens = LaneScreens.Create(source, console, fixture.Time);
        var appended = 0;
        using var journal = new DeliveryJournal(new byte[32], _ => appended++, _ => { }, history);
        var replayed = appended;
        var notices = new List<LaneNotice>();
        var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get, (_, _, _) => throw new InvalidOperationException(),
            notices.Add, fixture.Time)
        { Dispatch = (request, ct) => replier.ReplyAsync(request, cancellationToken: ct), BatchDispatch = true, Adapter = _ => agent };
        // As Program wires it (through LaneComposition): the public session shows the lane's deferral and parked error.
        source.QueueDeferral = scheduler.ReadDeferral;
        var sender = from ?? new DeliverySender("agent", Owner: false);
        var request = Guid.NewGuid();
        var results = new List<string>();
        // No modelled fault throws; a dispatch or resume exception leaves the request Unconfirmed with a notice, which
        // would satisfy the floor, so it must fail the case rather than be recorded as a result.
        async Task Pass()
        {
            await source.RefreshAsync();
            await screens.RefreshAsync(id);
            results.Add((await scheduler.DeliverNextAsync(id)).ToString());
        }
        await screens.RefreshAsync(id);
        var offered = scheduler.Offer(request, id, sender, body, current ?? (() => true), priority: priority);
        // Only a damaged history may refuse at the offer; every other case must be admitted as pending.
        if (history is null || offered.State != DeliveryOfferState.Refused)
        {
            Assert.Equal(DeliveryOfferState.Pending, offered.State);
            await Pass();
            for (var pass = 1; pass < passes; pass++)
            {
            if (between is { } wait) { await Task.Delay(wait, clock); }
            console.Settle(); settled?.Invoke(console); if (scheduler.HasPending(id) || scheduler.CanResume(id)) { await Pass(); }
        }
        }
        await source.RefreshAsync();
        var shown = source.Get(id);
        var queried = scheduler.Query(request, id, sender); var state = queried.State;
        return new(agent, fault, state,
            Recorded: console.Recorded.Count == 1 && console.Recorded[0].Contains(body) && !console.Box.Contains(body),
            NothingTyped: console.HostTyped.Length == 0 && state is DeliveryOfferState.Pending or DeliveryOfferState.Queued && scheduler.HasPending(id),
            Parked: shown is { QueueDeferral.LaneError: not null },
            Noticed: notices.Any(n => n.Cause == DeliveryNoticeCause.Unconfirmed),
            ForeignSubmitted: console.Recorded.Any(r => r.Contains(ComposerConsole.Foreign)),
            console.Box.Replace("\n", "\\n"), string.Join(",", results),
            offered, Saved: appended > replayed || journal.Find(request) is not null, Typed: console.HostTyped.Length > 0, Pending: scheduler.HasPending(id), Uncertain: scheduler.Uncertain, Code: queried.Code, Reason: queried.Reason,
            TakenBack: state == DeliveryOfferState.Unconfirmed && queried.Reason?.StartsWith("taken-back-offered-again as ", StringComparison.Ordinal) == true,
            Reoffered: notices.Any(n => n.Cause == DeliveryNoticeCause.Reoffered));
    }

    [Fact]
    public void A_scratch_protection_failure_refuses_typed_delivery_before_any_offer_is_recorded()
    {
        using var fixture = new Fixture();
        var queue = new DeliveryQueueStore(fixture.Root);
        var folder = Directory.CreateDirectory(Path.Combine(fixture.Root, "delivery-queue", ".transactions")).FullName;
        using var busy = File.Open(Path.Combine(folder, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var records = new List<byte[]>();
        using var lane = new LaneComposition(() => new AgentMessagingSettings { LaneDelivery = true }, () => true,
            new DeliveryGate(), new ReplyFlowTests.IntentRecorder(), new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, true)), fixture.Time), fixture.Root, _ => { },
            open: () => new(new byte[32], records.Add, _ => { }), openPriority: () => new(new byte[32], records.Add, _ => { }),
            recovery: _ => (() => true, () => false), openQueue: () => queue);
        Assert.Equal(DeliveryOfferState.Refused, lane.Offer(Guid.NewGuid(), "target", new("sender"), Body, () => true).State);
        Assert.Empty(records);
    }

    static (string Id, string Transcript) Session(Fixture fixture, AgentKind agent)
    {
        switch (agent)
        {
            case AgentKind.Claude:
                const string claude = "c1a0de00-0000-4000-8000-000000000011";
                var path = fixture.ClaudeTranscript(claude);
                fixture.ClaudeRegistration(claude, 300, path);
                Fixture.Append(path, Claude.User("plan it", 1), Claude.Assistant(2, "end_turn", Claude.Text("Done.")));
                fixture.Processes.Run(AgentKind.Claude, 300);
                return (claude, path);
            case AgentKind.Codex:
                const string codex = "c0de0000-0000-4000-8000-000000000012";
                var rollout = fixture.CodexTranscript(codex);
                fixture.CodexRegistration(codex, 400, rollout, status: "idle");
                Fixture.Append(rollout, Codex.Event(new { type = "task_started" }, 1), Codex.Event(new { type = "task_complete" }, 2));
                fixture.Processes.Run(AgentKind.Codex, 400);
                return (codex, rollout);
            default:
                const string copilot = "99999999-9999-4999-8999-999999999999";
                var events = fixture.CopilotSession(copilot, 100);
                Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.TurnEnd(3));
                fixture.Processes.Run(AgentKind.Copilot, 100);
                return (copilot, events);
        }
    }
}
