using System.ComponentModel;
using AgentBridge.App.Core;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;

// What a session row says: docs/design/ui.md §2.2, one test (or more) per rule, named after it,
// as pwa/test/unit/status.test.mjs has them.
public sealed class SessionStatusTests(ITestOutputHelper output)
{
    static StatusLine Said(Session s) => StatusRules.For(s);

    static Session Session(SessionStatus status = SessionStatus.Idle, Background? background = null, Question? question = null,
        IReadOnlyList<Subagent>? subagents = null, int? more = null, string? waitingOn = null, AgentKind agent = AgentKind.Copilot) => Make.Session(status: status, background: background, question: question, title: "Plan Migration to Windows App") with
        {
            Agent = agent,
            Status = question is not null ? SessionStatus.Waiting : status,
            Subagents = subagents,
            SubagentsMore = more,
            WaitingOn = waitingOn,
        };

    static Subagent Delegate(string id, SubagentKind kind = SubagentKind.Background, SubagentStatus status = SubagentStatus.Working, string? parent = null, string? name = null) =>
        new() { Id = id, Kind = kind, Status = status, Parent = parent, Name = name ?? $"Delegate {id}" };

    // The protocol's worked example (docs/protocol/examples/session-subagents.json): a delegate's
    // permission prompt while another delegate works and a nested task has finished.
    static Session Example(bool atMachine = false) => Session(
        background: Background.Of(2, 0),
        question: Make.Approval() with { Agent = "agent-c204", AnswerAtMachine = atMachine ? true : null },
        subagents:
        [
            Delegate("agent-c204", status: SubagentStatus.Waiting, name: "Read witness shell logic"),
            Delegate("agent-3a91", name: "Run full test suite"),
            Delegate("agent-7e55", SubagentKind.Task, SubagentStatus.Ended, parent: "agent-c204", name: "Review the witness change") with { Outcome = SubagentOutcome.Done },
        ],
        more: 2,
        waitingOn: "agent-c204");

    [Fact]
    public void Draft_queue_attention_is_additive_and_only_for_confirmed_draft_blocking()
    {
        var s = Session(question: Make.Free()) with
        { QueueDeferral = new("composerNotEmpty", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 120, true) };
        Assert.Equal("Waiting on you · Queue blocked by a draft in the input box", Said(s).Text);
        Assert.Equal(StatusTone.Needs, Said(s).Tone);
        Assert.Equal("Waiting on you", Said(s with { QueueDeferral = s.QueueDeferral with { DraftBlocked = false } }).Text);
        Assert.Equal("Waiting on you", Said(s with { QueueDeferral = s.QueueDeferral with { Reason = "busy" } }).Text);
    }

    [Fact]
    public void Parked_delivery_is_visible_without_replacing_session_state_even_with_no_pending_messages()
    {
        foreach (var reason in new[] { "composer-unverified", "foreign-draft" })
            foreach (var rule in Rules)
            {
                var session = ForRule(rule);
                var before = Said(session);
                var parked = session with
                { QueueDeferral = new("composerNotEmpty", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 0, true) { LaneError = reason } };
                var shown = Said(parked);
                Assert.Equal((before.Rule, before.Glyph, before.View, before.Tone, before.FirstFact),
                    (shown.Rule, shown.Glyph, shown.View, shown.Tone, shown.FirstFact));
                Assert.Equal([.. before.Facts, "Delivery lane parked; clear the input box at the machine"], shown.Facts);
                Assert.Contains("Delivery lane parked", shown.Label(null, null));
                Assert.Equal(shown.Text, Said(parked with { QueueDeferral = parked.QueueDeferral with { Reason = "busy", DraftBlocked = false } }).Text);
                // Chief S54: a doorbell park has no draft to clear.
                var held = Said(parked with { QueueDeferral = parked.QueueDeferral with { Reason = "doorbell-parked" } });
                Assert.Equal([.. before.Facts, "Delivery held until the session takes its notification"], held.Facts);
                Assert.DoesNotContain("clear the input box", held.Label(null, null));
            }
    }

    // #6853: the phone said "15 queued, oldest 25m" of a session whose own machine's app showed no queue at all.
    // Both read the host's QueueDeferral; the app now says the same figure, in pwa/js/status.js's words
    // ("waiting to be typed", in both since #6853).
    [Fact]
    public void A_pending_queue_reads_as_the_phone_reads_it_parked_or_not()
    {
        var session = Session(question: Make.Free());
        var queued = new QueueDeferral("busy", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1500, false) { PendingCount = 15 };
        Assert.Equal("Waiting on you · 15 waiting to be typed, oldest 25m", Said(session with { QueueDeferral = queued }).Text);
        Assert.Equal("Waiting on you · 15 waiting to be typed, oldest 25m · Delivery lane parked; clear the input box at the machine",
            Said(session with { QueueDeferral = queued with { LaneError = "foreign-draft" } }).Text);
        Assert.Equal("Waiting on you · 1 waiting to be typed, oldest 0s · Queue blocked by a draft in the input box",
            Said(session with { QueueDeferral = queued with { Reason = "composerNotEmpty", DraftBlocked = true, PendingCount = 1, OldestAgeSeconds = 0 } }).Text);
        Assert.Equal("Waiting on you · 3 waiting to be typed", Said(session with { QueueDeferral = queued with { PendingCount = 3, OldestAgeSeconds = -1 } }).Text);
    }

    [Fact]
    public void Rule_1_the_sessions_own_question_reads_Waiting_on_you_with_the_needs_glyph_in_needs_words()
    {
        var s = Said(Session(question: Make.Free()));
        Assert.Equal((1, StatusGlyph.Needs, "Waiting on you", StatusTone.Needs), (s.Rule, s.Glyph, s.Text, s.Tone));
    }

    [Fact]
    public void Rule_1_delegates_still_running_beside_the_question_are_counted_with_a_number_before_the_noun()
    {
        Assert.Equal("Waiting on you · 2 delegates still running", Said(Session(question: Make.Free(), background: Background.Of(2, 1))).Text);
        Assert.Equal("Waiting on you · 1 delegate still running", Said(Session(question: Make.Free(), subagents: [Delegate("a", SubagentKind.Task), Delegate("b", status: SubagentStatus.Ended)])).Text);
        // An idle background delegate waits to be woken: it is not running.
        Assert.Equal("Waiting on you", Said(Session(question: Make.Free(), subagents: [Delegate("a", status: SubagentStatus.Idle)])).Text);
        // The host counts background agents, untrimmed; running tasks are added from the list, and
        // a listed background agent is never counted twice. Ten background agents and a task, with
        // the task and seven of the ten listed, are eleven.
        Assert.Equal("Waiting on you · 11 delegates still running", Said(Session(question: Make.Free(), background: Background.Of(10, 0), more: 3,
            subagents: [Delegate("t", SubagentKind.Task), .. Enumerable.Range(0, 7).Select(i => Delegate($"b{i}"))])).Text);
    }

    [Fact]
    public void Rule_1_a_question_only_the_machine_can_answer_says_to_answer_it_there()
    {
        Assert.Equal("Waiting on you · answer at the machine", Said(Session(question: Make.Approval() with { AnswerAtMachine = true })).Text);
        Assert.Equal("Waiting on you · 1 delegate still running · answer at the machine", Said(Session(question: Make.Approval() with { AnswerAtMachine = true }, background: Background.Of(1, 0))).Text);
    }

    [Fact]
    public void Rule_1_wins_over_rule_2_the_sessions_own_question_is_the_sessions_even_while_a_delegate_waits_too()
    {
        var own = Example() with { WaitingOn = null, Question = Make.Free() };
        Assert.Equal((1, "Waiting on you · 2 delegates still running"), (Said(own).Rule, Said(own).Text));
    }

    [Fact]
    public void Rule_2_a_delegates_question_reads_Delegate_name_asks_named_from_the_delegate_list()
    {
        var s = Said(Example());
        Assert.Equal((2, StatusGlyph.Needs, "Delegate Read witness shell logic asks", StatusTone.Needs), (s.Rule, s.Glyph, s.Text, s.Tone));
        // The question's agent names it as waitingOn does.
        Assert.Equal("Delegate Read witness shell logic asks", Said(Example() with { WaitingOn = null }).Text);
    }

    [Fact]
    public void Rule_2_a_delegates_question_only_the_machine_can_answer_reads_name_asks_answer_at_the_machine()
    {
        Assert.Equal("Delegate Read witness shell logic asks · answer at the machine", Said(Example(atMachine: true)).Text);
    }

    [Fact]
    public void Rule_2_a_delegate_the_list_left_out_still_asks_without_a_name_the_host_never_gave()
    {
        Assert.Equal("A delegate asks", Said(Example() with { Subagents = null, WaitingOn = "agent-gone" }).Text);
    }

    [Fact]
    public void Rule_3_the_main_agents_turn_reads_Working_with_the_working_glyph_in_plain_words()
    {
        var s = Said(Session(SessionStatus.Working, Background.Of(1, 2)));
        Assert.Equal((3, StatusGlyph.Working, "Working", StatusTone.Plain), (s.Rule, s.Glyph, s.Text, s.Tone));
    }

    [Fact]
    public void Rule_3_a_foreground_task_agent_running_reads_Working_task_Delegate_name()
    {
        Assert.Equal("Working · task: Delegate Bisect RestartAfterResume", Said(Session(SessionStatus.Working, subagents:
        [
            Delegate("t2", SubagentKind.Task, parent: "t1", name: "Bisect RestartAfterResume"),
            Delegate("t1", SubagentKind.Task, name: "Find the flaky test"),
            Delegate("b1", name: "Run full test suite"),
        ])).Text);
    }

    [Fact]
    public void Rule_3_a_task_a_background_delegate_started_or_one_that_has_finished_is_not_the_main_agents()
    {
        Assert.Equal("Working", Said(Session(SessionStatus.Working, subagents:
        [
            Delegate("t9", SubagentKind.Task, parent: "b1", name: "Check the witness"),
            Delegate("b1", name: "Read witness shell logic"),
            Delegate("t1", SubagentKind.Task, SubagentStatus.Ended, name: "Done already"),
        ])).Text);
        // A parent the list left out can't be shown to be the main agent's.
        Assert.Equal("Working", Said(Session(SessionStatus.Working, subagents: [Delegate("t3", SubagentKind.Task, parent: "missing", name: "Orphan")])).Text);
    }

    [Fact]
    public void Rule_4_the_main_agent_idle_with_background_agents_reads_Delegating_to_N_agents_with_the_delegating_glyph()
    {
        var s = Said(Session(background: Background.Of(3, 1), subagents: [Delegate("a"), Delegate("b"), Delegate("c")]));
        Assert.Equal((4, StatusGlyph.Delegating, "Delegating to 3 agents", StatusTone.Plain), (s.Rule, s.Glyph, s.Text, s.Tone));
        Assert.Equal("Delegating to 1 agent", Said(Session(background: Background.Of(1, 0), subagents: [Delegate("a")])).Text);
    }

    [Fact]
    public void Rule_4_a_nested_delegate_counts_once_under_its_parent_and_a_list_cut_short_still_counts_them_all()
    {
        Assert.Equal("Delegating to 2 agents", Said(Session(background: Background.Of(2, 0), subagents: [Delegate("a"), Delegate("b", parent: "a")])).Text);
        Assert.Equal("Delegating to 5 agents", Said(Session(background: Background.Of(5, 0), more: 5)).Text);
    }

    [Fact]
    public void Rule_5_the_main_agent_idle_with_only_background_commands_reads_N_background_commands()
    {
        var s = Said(Session(background: Background.Of(0, 2)));
        Assert.Equal((5, StatusGlyph.Delegating, "2 background commands", StatusTone.Plain), (s.Rule, s.Glyph, s.Text, s.Tone));
        Assert.Equal("1 background command", Said(Session(background: Background.Of(0, 1))).Text);
    }

    [Fact]
    public void Rule_6_nothing_running_reads_Idle_with_the_idle_glyph()
    {
        var s = Said(Session());
        Assert.Equal((6, StatusGlyph.Idle, "Idle", StatusTone.Plain), (s.Rule, s.Glyph, s.Text, s.Tone));
    }

    [Fact]
    public void Rule_8_delegation_the_host_counts_but_cant_list_reads_Delegating_to_N_agents_details_not_reported()
    {
        var s = Said(Session(background: Background.Of(2, 0), agent: AgentKind.Claude));
        Assert.Equal((8, StatusGlyph.Delegating, "Delegating to 2 agents · details not reported", StatusTone.Plain), (s.Rule, s.Glyph, s.Text, s.Tone));
        // It refines rule 4 only: commands alone, or work alongside a turn, are their own rules.
        Assert.Equal(5, Said(Session(background: Background.Of(0, 1), agent: AgentKind.Claude)).Rule);
        Assert.Equal(3, Said(Session(SessionStatus.Working, Background.Of(1, 0), agent: AgentKind.Codex)).Rule);
    }

    // Rule 7 is an overlay: whatever rules 1-6 (and 8) chose stays, the badge is added, and the
    // words turn to the agent role.
    public static TheoryData<int> Rules => [1, 2, 3, 4, 5, 6, 8];

    static Session ForRule(int rule) => rule switch
    {
        1 => Session(question: Make.Free()),
        2 => Example(),
        3 => Session(SessionStatus.Working),
        4 => Session(background: Background.Of(2, 0), subagents: [Delegate("a"), Delegate("b")]),
        5 => Session(background: Background.Of(0, 1)),
        6 => Session(),
        _ => Session(background: Background.Of(1, 0), agent: AgentKind.Claude),
    };

    [Theory]
    [MemberData(nameof(Rules))]
    public void Rule_7_over_each_rule_an_agent_driving_keeps_its_glyph_and_words_adds_the_driven_badge_and_puts_the_words_in_agent_colour(int rule)
    {
        var person = Said(ForRule(rule));
        var agent = Said(ForRule(rule) with { Driver = DriverKind.Agent, DriverPrincipal = "homeassistant:0f1e2d3c" });
        Assert.Equal((rule, false), (person.Rule, person.Driven));
        Assert.Equal((person.Rule, person.Glyph, person.Text), (agent.Rule, agent.Glyph, agent.Text));
        Assert.Equal((true, StatusTone.Agent), (agent.Driven, agent.Tone));
    }

    [Fact]
    public void The_status_rules_keep_each_fact_apart_so_a_name_never_decides_where_one_ends()
    {
        Assert.Equal(["Waiting on you", "1 delegate still running", "answer at the machine"],
            Said(Session(question: Make.Approval() with { AnswerAtMachine = true }, background: Background.Of(1, 0))).Facts);
        var task = Said(Session(SessionStatus.Working, subagents: [Delegate("t1", SubagentKind.Task, name: "Idle · Read logs")]));
        Assert.Equal(["Working", "task: Delegate Idle - Read logs"], task.Facts);
        Assert.Equal("Working", task.FirstFact);
    }

    [Fact]
    public void A_delegate_named_with_commas_reads_aloud_as_one_name_not_as_facts_of_its_own()
    {
        var forged = Example() with { Subagents = [Delegate("agent-c204", status: SubagentStatus.Waiting, name: "x, idle, node-b")] };
        Assert.Equal("Plan Migration to Windows App, Delegate x idle node-b asks, node-a", Said(forged).Label("Plan Migration to Windows App", "node-a"));
        // What is drawn keeps the name's commas: only the label read aloud joins with them.
        Assert.Equal("Delegate x, idle, node-b asks", Said(forged).Text);
        var task = Session(SessionStatus.Working, subagents: [Delegate("t1", SubagentKind.Task, name: "a\uFF0C done\u3001 node-b")]);
        Assert.Equal("Plan Migration to Windows App, working · task: Delegate a done node-b, node-a", Said(task).Label("Plan Migration to Windows App", "node-a"));
    }

    [Fact]
    public void A_title_cannot_end_the_line_early_or_add_a_fact_so_its_commas_semicolons_and_stops_are_spaces()
    {
        Assert.Equal("Fix Idle done ok, idle, node-a", Said(Session()).Label("Fix. Idle; done, ok!", "node-a"));
        Assert.Equal("v1.2 fix, idle, node-a", Said(Session()).Label("v1.2 fix", "node-a"));
    }

    [Fact]
    public void A_session_the_host_is_ending_reads_Ending_session_with_the_ended_glyph_in_muted_words_whatever_it_was_doing()
    {
        var s = Said(Session(SessionStatus.Ending, Background.Of(2, 0)));
        Assert.Equal((StatusRules.Ending, StatusGlyph.Ended, "Ending session…", StatusTone.Muted), (s.Rule, s.Glyph, s.Text, s.Tone));
        Assert.True(Said(Session(SessionStatus.Ending) with { Driver = DriverKind.Agent }).Driven);
    }

    [Fact]
    public void The_glyph_is_named_with_its_state_as_a_row_reads_title_status_machine()
    {
        Assert.Equal("Plan Migration to Windows App, delegating to 2 agents, node-a", Said(ForRule(4)).Label("Plan Migration to Windows App", "node-a"));
        Assert.Equal("Plan Migration to Windows App, Delegate Read witness shell logic asks, node-a", Said(ForRule(2)).Label("Plan Migration to Windows App", "node-a"));
        Assert.Equal("Plan Migration to Windows App, 1 background command, node-a", Said(ForRule(5)).Label("Plan Migration to Windows App", "node-a"));
        // The diamond is only a shape, so the name says it in words.
        Assert.Equal("Plan Migration to Windows App, working, driven by an agent, node-a", Said(ForRule(3) with { Driver = DriverKind.Agent }).Label("Plan Migration to Windows App", "node-a"));
        Assert.Equal("Untitled session, idle", Said(Session()).Label(null, null));
    }

    // #6831: each status property a row binds reads the card's line, and an upsert raises them all,
    // so the rules ran again for every read, on the UI thread. They run once for each record.
    [Fact]
    public async Task A_cards_status_is_worked_out_once_for_each_session_record_it_is_given()
    {
        await using var connection = HostConnection.ForProfile("not-connected", new LockedDispatcher());
        var working = Session(SessionStatus.Working, subagents: [Delegate("t1", SubagentKind.Task, name: "Main agent")]);
        var card = new SessionCardViewModel(working, new CardContext
        {
            Host = connection, Deliveries = new Deliveries(connection, new LockedDispatcher()), Folds = new FoldStore(null),
            Capabilities = () => [],
        });
        try
        {
            var line = card.Line;
            Assert.Equal("Working · task: Delegate “Main agent”", line.Text);
            Assert.Same(line, card.Line);
            Assert.Equal("Working", card.RowStatus);

            card.Update(working with { Status = SessionStatus.Idle });
            Assert.NotSame(line, card.Line);
            Assert.Equal("Idle", card.RowStatus);
            Assert.Same(card.Line, card.Line);
        }
        finally { card.Detach(); }
    }


    // #6831 (done-when 3): the hang was the UI thread in GC on HostConnection.PostSessions ->
    // MainViewModel.OnUpsert -> SessionCardViewModel.Update and each property a row binds. Rows,
    // each with a working delegate (a third named as the main agent), are upserted 20 rounds over,
    // a round a simulated second (300 rows: 6,000 updates at 300 a second), through the dispatcher
    // and the main view model, each row reading what SessionRow binds whenever its card raises.
    // Measured as bytes allocated per update, not by the clock: an update must cost about the same
    // with 300 rows as with 30. Before the fix it was 71 KB at 30 rows and 627 KB at 300, as each
    // update arranged every row again.
    [Fact]
    public async Task An_update_costs_the_UI_thread_no_more_with_300_rows_than_with_30_at_one_update_per_row_a_second()
    {
        var (few, _) = await PerUpdateAsync(30);
        var (many, reads) = await PerUpdateAsync(300);
        output.WriteLine($"30 rows x 20 rounds (600 updates, 30 a second): {few:N0} bytes per update");
        output.WriteLine($"300 rows x 20 rounds (6,000 updates, 300 a second): {many:N0} bytes per update, {reads / 6000} bound reads per update");
        Assert.True(reads >= 6000 * 16L, $"{reads} bound reads for 6,000 updates");
        Assert.True(many < few * 2, $"{many:N0} bytes per update with 300 rows, {few:N0} with 30");
    }

    async Task<(long PerUpdate, long Reads)> PerUpdateAsync(int rows)
    {
        const int Rounds = 20;
        var ui = new LockedDispatcher();
        var clock = new FakeTimeProvider(Make.T0);
        await using var local = new HostConnection(_ => Task.FromException<AgentBridge.Local.LocalChannel>(new InvalidOperationException("Offline test")), ui);
        var machine = new Machine(Machine.LocalKey, local, new CardContext { Host = local, Deliveries = new Deliveries(local, ui), Folds = new FoldStore(null), Capabilities = () => local.Capabilities });
        var main = new MainViewModel(machine, new UsageViewModel(clock), order: new SessionOrder(null, clock));

        static Session Row(int i, int round) => Session(SessionStatus.Working, subagents:
            [Delegate($"toolu-{i:D4}", SubagentKind.Task, name: (i % 3) switch { 0 => "Main agent", 1 => "main-agent", _ => $"Reviewer {i}" })]) with
        {
            Id = $"s{i:D4}",
            Title = $"Session {i}",
            UpdatedAt = Make.T0.AddSeconds(round),
            Activity = new Activity { TurnCount = round + 1 },
        };

        ui.Post(() =>
        {
            local.Sessions.BeginSnapshot();
            for (var i = 0; i < rows; i++) { local.Sessions.Upsert(Row(i, 0)); }
            local.Sessions.EndSnapshot();
        });
        var cards = main.AllCards.ToList();
        Assert.Equal(rows, cards.Count);

        // What SessionRow.xaml binds (and its code-behind reads), read as x:Bind does when the card
        // raises that property, or all of them when it raises "".
        var reads = 0L;
        void Read(SessionCardViewModel c, string? name)
        {
            var all = string.IsNullOrEmpty(name);
            object?[] bound =
            [
                all || name == nameof(c.Title) ? c.Title : null,
                // SessionRow.StatusFigures(Card.RowStatus)
                all || name == nameof(c.RowStatus) ? c.RowStatus.Any(char.IsDigit) : null,
                all || name == nameof(c.RowPlace) ? c.RowPlace : null,
                all || name == nameof(c.Glyph) ? c.Glyph : null,
                all || name == nameof(c.GlyphLabel) ? c.GlyphLabel : null,
                all || name == nameof(c.StatusTone) ? c.StatusTone : null,
                all || name == nameof(c.RowLabel) ? c.RowLabel : null,
                all || name == nameof(c.AgeText) ? c.AgeText : null,
                all || name == nameof(c.ShowAge) ? c.ShowAge : null,
                all || name == nameof(c.Driven) ? c.Driven : null,
                all || name == nameof(c.Unread) ? c.Unread : null,
                all || name == nameof(c.GroupHeader) ? c.GroupHeader ?? "" : null,
                all || name == nameof(c.HasGroupHeader) ? c.HasGroupHeader : null,
                all || name == nameof(c.GroupHeaders) ? c.GroupHeaders : null,
                all || name == nameof(c.HasGroupHeaders) ? c.HasGroupHeaders : null,
                all || name == nameof(c.Queue) ? c.Queue.Badge : null,
                all || name == nameof(c.Queue) ? c.Queue.BadgeLabel : null,
                all || name == nameof(c.Queue) ? c.Queue.ShowBadge : null,
            ];
            reads += bound.Count(b => b is not null);
        }
        PropertyChangedEventHandler row = (sender, e) => Read((SessionCardViewModel)sender!, e.PropertyName);
        foreach (var c in cards) { c.PropertyChanged += row; Read(c, null); }
        try
        {
            // Once warm, as the app is after its first list: the first round is not measured.
            ui.Post(() => { for (var i = 0; i < rows; i++) { local.Sessions.Upsert(Row(i, 0) with { UpdatedAt = Make.T0.AddMilliseconds(1) }); } });
            reads = 0;
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var round = 1; round <= Rounds; round++)
            {
                for (var i = 0; i < rows; i++)
                {
                    // Each posted as HostConnection.PostSessions posts it.
                    var next = Row(i, round);
                    ui.Post(() => local.Sessions.Upsert(next));
                }
            }
            var perUpdate = (GC.GetAllocatedBytesForCurrentThread() - before) / (rows * Rounds);
            // Each record's rules are worked out once: every read of a card's line is the same line.
            foreach (var c in cards)
            {
                Assert.Same(c.Line, c.Line);
                Assert.StartsWith("Working", c.Line.Text);
            }
            return (perUpdate, reads);
        }
        finally
        {
            foreach (var c in cards) { c.PropertyChanged -= row; }
        }
    }
}