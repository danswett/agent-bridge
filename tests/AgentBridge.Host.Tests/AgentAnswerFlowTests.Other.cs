using System.Text.Json;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Claude;
using AgentBridge.Protocol;
using Xunit;

// #7947: a person's own words for a Claude question asked by itself with one choice, typed through the row the
// prompt draws after its last option, each send held to the screen as it is read in the typing turn.
public sealed partial class AgentAnswerFlowTests
{
    const string Colour = "Which colour should the banner be?";
    static readonly Dictionary<string, object> Violet = new() { [Colour] = new { other = "violet" } };

    // The prompt as Claude Code 2.1.340 draws it (captured Dec 16), under whatever the screen holds above it.
    static List<string> ColourPrompt() =>
    [
        "> ask me",
        "",
        "  Ask · Colour",
        "",
        "  " + Colour,
        "  > 1. Red",
        "       warm",
        "    2. Blue",
        "       calm",
        "    3. Green",
        "       fresh",
        "    4. Type something else",
        "",
        "  ↑/↓ to navigate · Enter to select · Esc to cancel",
        "",
    ];

    // The session now asks one question of one choice.
    async Task AskColourAsync()
    {
        Fixture.Append(claude, Claude.Assistant(second++, "tool_use", Claude.ToolUse("toolu_2", "AskUserQuestion", Claude.Ask((Colour, false, ["Red", "Blue", "Green"])))));
        await source.RefreshAsync();
    }

    string Coloured(string answer) => Claude.Answered("toolu_2", second++, new Dictionary<string, string> { [Colour] = answer });

    [Fact]
    public async Task A_Claude_question_asked_by_itself_or_in_a_form_with_headers_offers_an_answer_of_your_own()
    {
        Assert.All(source.Get(ClaudeId)!.Question!.Fields, f => Assert.True(f.AllowOther));
        await AskColourAsync();
        Assert.True(Assert.Single(source.Get(ClaudeId)!.Question!.Fields).AllowOther);
    }

    // #42 part b: the session's own form of two questions (Input), each drawn as walk B on #42 captured Claude Code 2.1.351.
    static readonly Dictionary<string, object> Written = new() { ["Which database?"] = new { other = "MariaDB" }, ["Which features?"] = new object[] { "Auth", new { other = "Audit" } } };
    const string Switch = "  ↑/↓ to navigate · ←/→ to switch · enter to select · esc to cancel";

    static List<string> DatabaseStep() =>
        ["  Ask  Database   Features   Submit", "", "  Which database?", "  > 1. PostgreSQL", "       About PostgreSQL", "    2. SQLite", "       About SQLite",
            "    3. DuckDB", "       About DuckDB", "    4. Type something else", "", Switch];

    static List<string> FeaturesStep() =>
        ["  Ask  Database √   Features   Submit", "", "  Which features?", "  > 1. [ ] Auth", "           About Auth", "    2. [ ] Billing", "           About Billing",
            "    3. [ ] Search", "           About Search", "    4. [ ] Type something else", "       Next", "", "  ↑/↓ to navigate · ←/→ to switch · space to toggle · esc to cancel"];

    static List<string> ReviewStep(string features) =>
        ["  Ask  Database √   Features √   Submit", "", "  Database:  MariaDB", "  Features:  " + features, "", "  > 1. Submit answers", "    2. Cancel", "", Switch];

    [Fact]
    public async Task A_form_with_words_of_your_own_is_typed_a_question_at_a_time_each_planned_from_its_screen_then_delivered()
    {
        injector.Screen = DatabaseStep();
        var steps = 0;
        injector.OnInject = _ =>
        {
            steps++;
            if (steps == 1) { injector.Screen = FeaturesStep(); }
            else if (steps == 2) { injector.Screen = ReviewStep("Auth, Audit"); }
            else { Fixture.Append(claude, Recorded("MariaDB", "Auth, Audit")); }
        };

        var typed = 0;
        var result = await Answerer().AnswerAsync(Request(ClaudeId, "toolu_1", Written), watch: new DeliveryWatch(_ => typed++));

        Assert.Equal(new AnswerResult(AnswerOutcome.Delivered), result);
        Assert.Equal(1, typed);
        Assert.Equal(3, injector.Plans.Count);
        Assert.Equal([KeyPlan.Down + KeyPlan.Down + KeyPlan.Down, "MariaDB", ""], injector.Plans[0].Plan.Sends.Select(s => s.Text));
        Assert.Equal([" ", KeyPlan.Down, KeyPlan.Down, KeyPlan.Down, "Audit", "", ""], injector.Plans[1].Plan.Sends.Select(s => s.Text));
        Assert.Equal(("", true), (Assert.Single(injector.Plans[2].Plan.Sends).Text, injector.Plans[2].Plan.Sends[0].Enter));
        Assert.All(injector.Plans, p => Assert.All(p.Plan.Sends, s => Assert.NotEmpty(s.Expect!)));
        Assert.DoesNotContain(logged, l => l.Contains("MariaDB", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_forms_review_that_does_not_read_back_the_answer_is_never_submitted_and_the_rest_is_left_at_the_machine()
    {
        injector.Screen = DatabaseStep();
        injector.OnInject = _ => injector.Screen = injector.Plans.Count == 1 ? FeaturesStep() : ReviewStep("Auth");
        var typed = 0;

        var result = await Answerer().AnswerAsync(Request(ClaudeId, "toolu_1", Written), watch: new DeliveryWatch(_ => typed++));

        Assert.NotEqual(AnswerOutcome.Delivered, result.Outcome);
        Assert.Contains("finish it at the machine", result.Reason);
        Assert.Equal(2, injector.Plans.Count);
        // Its questions were typed but the form was never submitted, so no client hears that every key has gone (#9125 review).
        Assert.Equal(0, typed);
    }

    // #9125 review, P1: the admission checks hold for the first step only. A call interrupted, or agent-ha-bridge started, once
    // that step is typed stops the form there, even when the next screen reads as planned (a replacement asking the same):
    // nothing more is typed, and what was typed is unconfirmed, never typed again.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_form_stops_after_a_step_once_its_call_is_interrupted_or_agent_ha_bridge_starts(bool interrupted)
    {
        injector.Screen = DatabaseStep();
        injector.OnInject = _ =>
        {
            injector.Screen = injector.Plans.Count == 1 ? FeaturesStep() : ReviewStep("Auth, Audit");
            if (injector.Plans.Count > 1) { return; }
            if (interrupted) { Fixture.Append(claude, Claude.User("[Request interrupted by user]", second++)); }
            else { probe.Answers = new Queue<string?>(["agent-ha-bridge is running for this user"]); }
        };

        var result = await Answerer().AnswerAsync(Request(ClaudeId, "toolu_1", Written));

        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Contains("finish it at the machine", result.Reason);
        Assert.Single(injector.Plans);
    }

    // #9125 review, P1 (second read): the check before a step is not enough, since the call can be interrupted while the
    // step's own keys go. Every send of every step is fenced, so a key after the interruption is never typed.
    [Fact]
    public async Task A_form_stops_between_the_keys_of_a_step_once_its_call_is_interrupted()
    {
        injector.Screen = DatabaseStep();
        injector.Fenced = true;
        injector.OnSend = (_, i) =>
        {
            if (injector.Plans.Count == 2 && i == 0) { Fixture.Append(claude, Claude.User("[Request interrupted by user]", second++)); }
        };
        injector.OnInject = _ => injector.Screen = injector.Plans.Count == 1 ? FeaturesStep() : ReviewStep("Auth, Audit");

        var result = await Answerer().AnswerAsync(Request(ClaudeId, "toolu_1", Written));

        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Contains("finish it at the machine", result.Reason);
        Assert.Equal(2, injector.Plans.Count);
        // The first step's three sends and the second step's first: nothing after the interruption.
        Assert.Equal(4, injector.Sent);
    }

    // #9125 review, P2 (second read): a check that throws once keys have gone ends the typing as unfinished, so the answer
    // is settled as unconfirmed with what was typed kept, never refused as though nothing had been.
    [Fact]
    public async Task A_form_whose_check_throws_after_a_step_is_typed_is_unconfirmed_not_refused()
    {
        injector.Screen = DatabaseStep();
        injector.OnInject = _ =>
        {
            injector.Screen = FeaturesStep();
            probe.Throws = new IOException("the probe's pipe broke");
        };

        var result = await Answerer().AnswerAsync(Request(ClaudeId, "toolu_1", Written));

        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Contains("finish it at the machine", result.Reason);
        Assert.Single(injector.Plans);
    }

    // #9125 review, P1a and P1b (Q35): the fence between a form's steps holds the process and the transcript the first step was
    // checked against, not just a Claude process of that pid and a file at that path.
    [Theory]
    [InlineData("restarted")]
    [InlineData("cut short")]
    [InlineData("rebound")]
    public async Task A_form_stops_after_a_step_once_its_process_is_another_or_its_transcript_is_not_the_one_read(string how)
    {
        // Rebound: the session now lists another pid, while ProcessOf still holds the first (discovery's next pass not yet run).
        var seen = new Seen(source) { Bound = source.ProcessOf(ClaudeId) };
        injector.Screen = DatabaseStep();
        injector.OnInject = _ =>
        {
            injector.Screen = injector.Plans.Count == 1 ? FeaturesStep() : ReviewStep("Auth, Audit");
            if (injector.Plans.Count > 1) { return; }
            if (how == "restarted") { f.Processes.Run(AgentKind.Claude, 300, startedAt: Fixture.T0); }
            else if (how == "rebound") { f.ClaudeRegistration(ClaudeId, 301, claude); f.Processes.Run(AgentKind.Claude, 301); source.RefreshAsync().GetAwaiter().GetResult(); }
            else { File.WriteAllText(claude, ""); }
        };

        var result = await Answerer(from: seen).AnswerAsync(Request(ClaudeId, "toolu_1", Written));

        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Contains("finish it at the machine", result.Reason);
        Assert.Single(injector.Plans);
    }

    // #9125 DELTA (Q35): the fence binds to what admission checked. The process is the session's bound one by its start,
    // not whatever now runs at that pid; the transcript is marked as Find read it, not as it is once the screen has been read.
    [Theory]
    [InlineData("pid reused")]
    [InlineData("replaced after Find")]
    public async Task A_form_is_not_typed_past_what_admission_checked_when_its_pid_is_reused_or_its_transcript_replaced_after_it_was_read(string how)
    {
        injector.Screen = DatabaseStep();
        injector.OnInject = _ => injector.Screen = injector.Plans.Count == 1 ? FeaturesStep() : ReviewStep("Auth, Audit");
        var seen = new Seen(source) { Bound = source.ProcessOf(ClaudeId) };
        if (how == "pid reused") { f.Processes.Run(AgentKind.Claude, 300, startedAt: Fixture.T0); }
        else
        {
            injector.OnRead = () =>
            {
                if (injector.Reads != 1) { return; }
                var length = (int)new FileInfo(claude).Length;
                File.WriteAllText(claude, new string('x', length - 1) + "\n");
            };
        }

        var result = await Answerer(from: seen).AnswerAsync(Request(ClaudeId, "toolu_1", Written));

        Assert.NotEqual(AnswerOutcome.Delivered, result.Outcome);
        Assert.True(injector.Plans.Count <= 1, $"{injector.Plans.Count} steps typed: {result.Reason}");
        if (how == "pid reused") { Assert.Empty(injector.Plans); }
    }

    // #8063 for a form (#9125 review, P2): in an East Asian code page only plain ASCII is one cell for certain, so words of
    // any of its questions that are not are refused before any key, as for a question asked by itself.
    [Fact]
    public async Task A_form_with_words_that_are_not_plain_ASCII_in_an_East_Asian_code_page_is_refused_with_nothing_typed()
    {
        injector.Screen = DatabaseStep();
        injector.CodePage = new(932, 2);
        var accented = new Dictionary<string, object> { ["Which database?"] = "PostgreSQL", ["Which features?"] = new object[] { "Auth", new { other = "Audité" } } };

        var result = await Answerer().AnswerAsync(Request(ClaudeId, "toolu_1", accented));

        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Contains("East Asian code page", result.Reason);
        Assert.Empty(injector.Plans);
    }

    [Fact]
    public async Task A_form_with_words_is_refused_with_nothing_typed_when_its_first_question_is_not_on_the_screen()
    {
        injector.Screen = FeaturesStep();

        var result = await Answerer().AnswerAsync(Request(ClaudeId, "toolu_1", Written));

        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Empty(injector.Plans);
    }

    [Fact]
    public async Task Words_of_your_own_are_typed_into_Claudes_free_text_row_held_to_the_screen_and_delivered_once_recorded()
    {
        await AskColourAsync();
        injector.Screen = ColourPrompt();
        injector.OnInject = _ => Fixture.Append(claude, Coloured("violet"));

        var result = await Answerer().AnswerAsync(Request(ClaudeId, "toolu_2", Violet));

        Assert.Equal(new AnswerResult(AnswerOutcome.Delivered), result);
        var (pid, plan) = Assert.Single(injector.Plans);
        Assert.Equal(300, pid);
        Assert.Equal([(KeyPlan.Down + KeyPlan.Down + KeyPlan.Down, false), ("violet", false), ("", true)], plan.Sends.Select(s => (s.Text, s.Enter)));
        // Every send is held to rows of the screen read in this typing turn: nothing of it goes blind.
        Assert.All(plan.Sends, s => Assert.NotEmpty(s.Expect!));
        Assert.Equal([new ScreenRow(4, "  Which colour should the banner be?"), new ScreenRow(11, "  > 4. violet")], plan.Sends[2].Expect!);
        Assert.DoesNotContain(logged, l => l.Contains("violet", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Words_Claude_recorded_differently_are_never_reported_delivered()
    {
        await AskColourAsync();
        injector.Screen = ColourPrompt();
        injector.OnInject = _ => Fixture.Append(claude, Coloured("Red"));

        var result = await Answerer().AnswerAsync(Request(ClaudeId, "toolu_2", Violet));

        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
    }

    public static TheoryData<string, List<string>?> Unusable => new()
    {
        { "the screen cannot be read", null },
        { "the prompt is not on the screen", ["> ask me", "", "  thinking"] },
        { "the selection has moved", [.. ColourPrompt().Select(r => r == "  > 1. Red" ? "    1. Red" : r == "    2. Blue" ? "  > 2. Blue" : r)] },
    };

    [Theory, MemberData(nameof(Unusable))]
    public async Task Words_of_your_own_are_refused_with_nothing_typed_when_Claudes_prompt_cannot_be_read_as_it_is_known(string what, List<string>? screen)
    {
        await AskColourAsync();
        injector.Screen = screen;

        var result = await Answerer().AnswerAsync(Request(ClaudeId, "toolu_2", Violet));

        Assert.True(result.Outcome == AnswerOutcome.Refused, what);
        Assert.Contains("answer at the machine", result.Reason);
        Assert.Empty(injector.Plans);
        // Refused before it was claimed: the same question still takes an option.
        injector.OnInject = _ => Fixture.Append(claude, Coloured("Blue"));
        Assert.Equal(AnswerOutcome.Delivered, (await Answerer().AnswerAsync(Request(ClaudeId, "toolu_2", new Dictionary<string, object> { [Colour] = "Blue" }))).Outcome);
    }

    // #7986 review, P1 (gpt): the review-screen Enter is pressed 1.5 s after an answer Claude has not recorded, bound to no
    // screen. Words of your own submit directly (the captured prompt has no review screen), so that Enter had nothing of this
    // answer to finish and went wherever the session's input was by then. It is never sent on this path: an answer not
    // recorded in time is unconfirmed, with exactly the three held sends typed and nothing after them.
    [Fact]
    public async Task Words_of_your_own_never_get_the_unbound_review_Enter_when_Claude_is_slow_to_record_them()
    {
        await AskColourAsync();
        injector.Screen = ColourPrompt();

        var result = await Answerer().AnswerAsync(Request(ClaudeId, "toolu_2", Violet));

        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Contains("did not record an answer", result.Reason);
        var (_, plan) = Assert.Single(injector.Plans);
        Assert.Equal(3, plan.Sends.Count);
        Assert.DoesNotContain(logged, l => l.Contains("review screen", StringComparison.Ordinal));
    }

    // An option still gets it: several questions end on a review screen, and that walk was verified with it.
    [Fact]
    public async Task An_option_answer_Claude_is_slow_to_record_still_gets_its_one_review_Enter()
    {
        await AskColourAsync();

        var result = await Answerer().AnswerAsync(Request(ClaudeId, "toolu_2", new Dictionary<string, object> { [Colour] = "Blue" }));

        Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome);
        Assert.Equal(2, injector.Plans.Count);
        Assert.Equal([("", true)], injector.Plans[1].Plan.Sends.Select(s => (s.Text, s.Enter)));
    }

    [Fact]
    public async Task Words_typed_and_not_yet_recorded_are_read_again_after_a_restart_and_never_typed_again()
    {
        await AskColourAsync();
        injector.Screen = ColourPrompt();
        var request = Request(ClaudeId, "toolu_2", Violet);
        var first = await Answerer().AnswerAsync(request, sender: "phone");
        Assert.Equal(AnswerOutcome.Unconfirmed, first.Outcome);
        var typed = injector.Plans.Count;
        var reads = injector.Reads;

        // Read again by a new service, there is no screen to plan from and none is read: only what Claude recorded.
        injector.Screen = null;
        Fixture.Append(claude, Coloured("violet"));
        Assert.Equal(new AnswerResult(AnswerOutcome.Delivered), await Answerer().AnswerAsync(request, sender: "phone"));
        Assert.Equal((typed, reads), (injector.Plans.Count, injector.Reads));
    }

    [Fact]
    public async Task An_option_is_still_typed_without_reading_the_screen()
    {
        await AskColourAsync();
        injector.OnInject = _ => Fixture.Append(claude, Coloured("Blue"));

        var result = await Answerer().AnswerAsync(Request(ClaudeId, "toolu_2", new Dictionary<string, object> { [Colour] = "Blue" }));

        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(0, injector.Reads);
        Assert.Equal([(KeyPlan.Down, true)], Assert.Single(injector.Plans).Plan.Sends.Select(s => (s.Text, s.Enter)));
    }
}