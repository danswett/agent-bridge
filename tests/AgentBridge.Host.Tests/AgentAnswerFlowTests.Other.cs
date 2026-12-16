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
    public async Task A_Claude_question_asked_by_itself_offers_an_answer_of_your_own_and_one_among_several_does_not()
    {
        Assert.All(source.Get(ClaudeId)!.Question!.Fields, f => Assert.Null(f.AllowOther));
        await AskColourAsync();
        Assert.True(Assert.Single(source.Get(ClaudeId)!.Question!.Fields).AllowOther);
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
        Assert.Equal(new ScreenRow(11, "  > 4. violet"), Assert.Single(plan.Sends[2].Expect!));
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