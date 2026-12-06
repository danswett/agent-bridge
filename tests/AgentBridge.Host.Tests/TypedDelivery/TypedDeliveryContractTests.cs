using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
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

    // Cases main fails today (no resume for Claude/Codex handoffs, none for a Copilot Enter that was written but not taken, and a
    // dim suggestion read as a draft). They assert only the floor main meets; items 3/4 move each to Meets as it is fixed.
    static readonly (AgentKind, ComposerFault)[] Red =
    [
        (AgentKind.Copilot, ComposerFault.EnterSwallowed),
        (AgentKind.Claude, ComposerFault.EnterSwallowed), (AgentKind.Claude, ComposerFault.ScreenChangePartway),
        (AgentKind.Claude, ComposerFault.ForeignParagraph), (AgentKind.Claude, ComposerFault.UnreadableScreen),
        (AgentKind.Claude, ComposerFault.DimSuggestion),
        (AgentKind.Codex, ComposerFault.EnterSwallowed), (AgentKind.Codex, ComposerFault.ScreenChangePartway),
        (AgentKind.Codex, ComposerFault.ForeignParagraph), (AgentKind.Codex, ComposerFault.UnreadableScreen),
    ];

    static IEnumerable<(AgentKind Agent, ComposerFault Fault)> Cases() =>
        new[] { AgentKind.Copilot, AgentKind.Claude, AgentKind.Codex }.SelectMany(a => Shared.Select(f => (a, f)))
            .Append((AgentKind.Copilot, ComposerFault.PickerOpen)).Append((AgentKind.Claude, ComposerFault.DimSuggestion));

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
        // A dim suggestion is the agent's own hint, not a draft: the item must be delivered, not deferred for ever.
        Assert.True(fault == ComposerFault.DimSuggestion ? end.Recorded : end.Recorded || end.NothingTyped || end.Parked, end.ToString());
    }

    [Theory]
    [MemberData(nameof(RedOnMain))]
    [Trait("Contract", "RedOnMain")]
    public async Task Red_on_main_a_typed_delivery_is_at_least_never_silently_lost(AgentKind agent, ComposerFault fault) =>
        (await DeliverAsync(agent, fault)).AssertFloor();

    sealed record End(AgentKind Agent, ComposerFault Fault, DeliveryOfferState State, bool Recorded, bool NothingTyped, bool Parked,
        bool Noticed, bool ForeignSubmitted, string Box, string Results)
    {
        // What main meets everywhere: nothing is reported delivered that the agent did not record, a person's text is never
        // submitted, and a typed send that is neither recorded nor parked at least tells someone it is unconfirmed.
        public void AssertFloor()
        {
            Assert.False(ForeignSubmitted, ToString());
            Assert.True(State != DeliveryOfferState.Delivered || Recorded, ToString());
            Assert.True(Recorded || NothingTyped || State == DeliveryOfferState.Unconfirmed && (Parked || Noticed), ToString());
        }
    }

    static async Task<End> DeliverAsync(AgentKind agent, ComposerFault fault)
    {
        using var fixture = new Fixture();
        var (id, transcript) = Session(fixture, agent);
        await using var source = fixture.Source();
        await source.RefreshAsync();
        await using var clock = new PollClock();
        var console = new ComposerConsole(agent, transcript, fault);
        var gate = new DeliveryGate();
        var replier = new ReplyService(gate, source, fixture.Processes, console, console, console, new ReplyOptions
        {
            CopilotHome = fixture.CopilotHome, PlatformSupported = true, PreRead = agent != AgentKind.Copilot,
            ConfirmTimeout = TimeSpan.FromSeconds(2), PollInterval = TimeSpan.FromMilliseconds(25),
            SubmitAfter = TimeSpan.FromMilliseconds(200), ImageWait = TimeSpan.FromMilliseconds(500), Time = clock,
        });
        var screens = LaneScreens.Create(source, console, fixture.Time);
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { });
        var notices = new List<LaneNotice>();
        var scheduler = new DeliveryLaneScheduler(journal, gate, screens.Get, (_, _, _) => throw new InvalidOperationException(),
            notices.Add, fixture.Time)
        { Dispatch = (request, ct) => replier.ReplyAsync(request, cancellationToken: ct), BatchDispatch = true, Adapter = _ => agent };
        var sender = new DeliverySender("agent", Owner: false);
        var request = Guid.NewGuid();
        var results = new List<string>();
        async Task Pass()
        {
            await source.RefreshAsync();
            await screens.RefreshAsync(id);
            try { results.Add((await scheduler.DeliverNextAsync(id)).ToString()); }
            catch (Exception e) { results.Add(e.GetType().Name); }
        }
        await screens.RefreshAsync(id);
        Assert.Equal(DeliveryOfferState.Pending, scheduler.Offer(request, id, sender, Body, () => true).State);
        await Pass();
        console.Settle();
        if (scheduler.HasPending(id) || scheduler.CanResume(id)) { await Pass(); }
        var state = scheduler.Query(request, id, sender).State;
        return new(agent, fault, state,
            Recorded: console.Recorded.Count == 1 && console.Recorded[0].Contains(Body) && !console.Box.Contains(Body),
            NothingTyped: console.HostTyped.Length == 0 && state is DeliveryOfferState.Pending or DeliveryOfferState.Queued && scheduler.HasPending(id),
            Parked: scheduler.CanResume(id) || scheduler.ReadDeferral(id)?.LaneError is not null,
            Noticed: notices.Any(n => n.Cause == DeliveryNoticeCause.Unconfirmed),
            ForeignSubmitted: console.Recorded.Any(r => r.Contains(ComposerConsole.Foreign)),
            console.Box.Replace("\n", "\\n"), string.Join(",", results));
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
