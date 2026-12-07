using System.Text;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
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
            .Append((AgentKind.Claude, ComposerFault.AdoptedDimSuggestion));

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

    // #6110: Copilot CLI 1.0.122 shows at most max(3, (height - 4) / 2) word-wrapped input lines and scrolls the rest out of
    // its box, where the host cannot read its own words back. Main sized the whole window, typed this, and parked it.
    [Fact]
    public async Task A_message_over_the_Copilot_line_cap_is_refused_by_name_before_any_key()
    {
        var end = await DeliverAsync(AgentKind.Copilot, ComposerFault.None, body: string.Join(" ", Enumerable.Repeat("lane", 320)));
        Assert.True(end is { State: DeliveryOfferState.Refused, Typed: false, Pending: false, Uncertain: false }, end.ToString());
    }

    // #6110: Copilot draws a paste over several frames. Main read the box once, half drawn, and sent no Enter.
    [Fact]
    public async Task A_box_still_drawing_the_words_is_submitted_within_one_safe_point()
    {
        var end = await DeliverAsync(AgentKind.Copilot, ComposerFault.None, setup: c => c.Lag = 3);
        Assert.True(end.MeetsContract && !end.Results.Contains(','), end.ToString());
    }

    // #6110: a recovery look at a box Copilot is still redrawing keeps the lane's words for the next safe point's one fenced
    // Enter. Main gave them up at that look and left them unsubmitted in the box.
    [Fact]
    public async Task A_recovery_look_at_a_half_drawn_box_keeps_ownership()
    {
        var reads = 2;
        var end = await DeliverAsync(AgentKind.Copilot, ComposerFault.ScreenChangePartway, settled: c => { c.Redraw(reads); reads = 0; }, passes: 3);
        Assert.True(end.MeetsContract && end.Recorded, end.ToString());
    }

    // #6110: Copilot took the Enter but recorded the prompt only after the confirmation ended; once it shows, the parked send
    // is delivered. Main freed the lane and left a stale unconfirmed receipt.
    [Fact]
    public async Task A_parked_send_the_agent_later_records_ends_delivered()
    {
        var end = await DeliverAsync(AgentKind.Copilot, ComposerFault.None, setup: c => c.LateRecord = true);
        Assert.True(end.MeetsContract, end.ToString());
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

    // Parked is what a person sees (the public session errored with the lane-parked attention, as the fleet list and PWA
    // show it); Noticed and State are what the sender is told. Neither reads the scheduler's private parked entry.
    sealed record End(AgentKind Agent, ComposerFault Fault, DeliveryOfferState State, bool Recorded, bool NothingTyped, bool Parked,
        bool Noticed, bool ForeignSubmitted, string Box, string Results, DeliveryOfferStatus Offered, bool Saved, bool Typed, bool Pending, bool Uncertain)
    {
        // What main meets everywhere: nothing is reported delivered that the agent did not record, a person's text is never
        // submitted, and a typed send that is neither recorded nor parked at least tells someone it is unconfirmed.
        public void AssertFloor()
        {
            Assert.False(ForeignSubmitted, ToString());
            Assert.True(State != DeliveryOfferState.Delivered || Recorded, ToString());
            Assert.True(Recorded || NothingTyped || State == DeliveryOfferState.Unconfirmed && (Parked || Noticed), ToString());
        }

        bool Delivered => Recorded && State == DeliveryOfferState.Delivered && !Parked;

        // With no fault (and for a dim suggestion, the agent's own hint and not a draft) a healthy composer must deliver
        // within the safe point: staying queued with nothing typed is the original #4791 stall, not a pass. A send the
        // agent recorded must end fully delivered: a stale unconfirmed receipt invites a duplicate resend, and a parked
        // lane tells the person to clear a box that is already empty. Fixing only one of the two is not a pass.
        public bool MeetsContract => Recorded || Fault is ComposerFault.None or ComposerFault.DimSuggestion or ComposerFault.AdoptedDimSuggestion
            ? Delivered : NothingTyped || Parked;
    }

    static async Task<End> DeliverAsync(AgentKind agent, ComposerFault fault, DeliveryJournalRecord[]? history = null, DeliverySender? from = null,
        string body = Body, Action<ComposerConsole>? setup = null, Action<ComposerConsole>? settled = null, int passes = 2)
    {
        using var fixture = new Fixture();
        var (id, transcript) = Session(fixture, agent);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        await using var clock = new PollClock();
        // A session the host started has the environment LaunchService gives it; one it did not start has the person's own.
        var environment = fault == ComposerFault.AdoptedDimSuggestion ? null
            : AgentEnvironment.For(fixture.CopilotHome, fixture.ClaudeHome, fixture.CodexHome, claudeConfigDirExplicit: null);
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
        var offered = scheduler.Offer(request, id, sender, body, () => true);
        // Only a damaged history may refuse at the offer; every other case must be admitted as pending.
        if (history is null || offered.State != DeliveryOfferState.Refused)
        {
            Assert.Equal(DeliveryOfferState.Pending, offered.State);
            await Pass();
            for (var pass = 1; pass < passes; pass++)
            {
                console.Settle();
                settled?.Invoke(console);
                if (scheduler.HasPending(id) || scheduler.CanResume(id)) { await Pass(); }
            }
        }
        await source.RefreshAsync();
        var shown = source.Get(id);
        var state = scheduler.Query(request, id, sender).State;
        return new(agent, fault, state,
            Recorded: console.Recorded.Count == 1 && console.Recorded[0].Contains(body) && !console.Box.Contains(body),
            NothingTyped: console.HostTyped.Length == 0 && state is DeliveryOfferState.Pending or DeliveryOfferState.Queued && scheduler.HasPending(id),
            Parked: shown is { Status: SessionStatus.Errored, Attention: { Code: "lane-parked", Reason: not null } },
            Noticed: notices.Any(n => n.Cause == DeliveryNoticeCause.Unconfirmed),
            ForeignSubmitted: console.Recorded.Any(r => r.Contains(ComposerConsole.Foreign)),
            console.Box.Replace("\n", "\\n"), string.Join(",", results),
            offered, Saved: appended > replayed || journal.Find(request) is not null, Typed: console.HostTyped.Length > 0, Pending: scheduler.HasPending(id), Uncertain: scheduler.Uncertain);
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
