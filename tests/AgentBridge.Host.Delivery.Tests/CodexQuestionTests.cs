using System.Text.Json;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Codex;
using AgentBridge.Host.Delivery.Copilot;
using Xunit;

// #7947: Codex's blocking question. The screens and the rollout lines are as read from a live codex-cli 0.172.0 session in
// Plan mode on Dec 16 (a throwaway session, 120x45).
public class CodexQuestionTests
{
    const string Arguments = """{"questions":[{"header":"Size","id":"size","question":"Which size should the banner be?","options":[{"label":"Small","description":"compact"},{"label":"Large","description":"roomy"}]}]}""";
    const string Footer = "  tab to add notes | enter to submit answer | esc to interrupt";
    static readonly CodexAsk Size = new("size", "Which size should the banner be?", ["Small", "Large"]);

    static CodexAsk Ask(string arguments = Arguments) { using var doc = JsonDocument.Parse(arguments); return CodexQuestionForm.Read(doc.RootElement).Ask!; }

    // As the prompt opened (captured), under whatever the screen holds above it; `marked` moves the mark as Down does.
    static List<string> Opened(int marked = 0) =>
    [
        "  with one short line repeating my answer and any notes exactly.",
        "",
        "",
        "  Question 1/1 (1 unanswered)",
        "  Which size should the banner be?",
        "",
        (marked == 0 ? "  › " : "    ") + "1. Small              compact",
        (marked == 1 ? "  › " : "    ") + "2. Large              roomy",
        (marked == 2 ? "  › " : "    ") + "3. None of the above  Optionally, add details in notes (tab)",
        "",
        Footer,
        "",
    ];

    static List<string> With(Action<List<string>> change, int marked = 0) { var rows = Opened(marked); change(rows); return rows; }

    [Fact]
    public void The_calls_one_question_is_read_with_its_id_and_its_options_in_order()
    {
        Assert.Equal(("size", "Which size should the banner be?"), (Ask().Id, Ask().Text));
        Assert.Equal(["Small", "Large"], Ask().Options);
    }

    [Theory]
    [InlineData("""{"questions":[]}""", "could not be read")]
    [InlineData("""{"questions":[{"id":"a","question":"One?","options":["S"]},{"id":"b","question":"Two?","options":["L"]}]}""", "several questions")]
    [InlineData("""{"questions":[{"question":"One?","options":["S"]}]}""", "could not be read")]
    [InlineData("""{"questions":[{"id":"a","question":"One?","options":[]}]}""", "could not be read")]
    [InlineData("""{"questions":[{"id":"a","question":"One?","options":["S","S"]}]}""", "could not be read")]
    [InlineData("""{"questions":[{"id":"a","question":"One?","options":["S","None of the above"]}]}""", "could not be read")]
    public void A_call_that_is_not_one_question_of_distinct_options_is_answered_at_the_machine(string arguments, string why)
    {
        using var doc = JsonDocument.Parse(arguments);
        var (ask, problem) = CodexQuestionForm.Read(doc.RootElement);
        Assert.Null(ask);
        Assert.Contains(why, problem);
        Assert.Contains("answer at the machine", problem);
    }

    [Fact]
    public void The_prompt_is_found_as_captured_with_the_row_that_is_marked()
    {
        var (screen, problem) = CodexQuestionScreen.Read(Opened(), Size);
        Assert.Null(problem);
        Assert.Equal((6, 3, 0, 10), (screen!.FirstOption, screen.Count, screen.Marked, screen.Footer));
        // Held from the counter line to the footer, exactly as read.
        Assert.Equal(Enumerable.Range(3, 8), screen.Rows.Select(r => r.Row));
        Assert.Equal("  › 1. Small              compact", screen.Rows.Single(r => r.Row == 6).Text);
        Assert.Equal(2, CodexQuestionScreen.Read(Opened(marked: 2), Size).Screen!.Marked);
    }

    [Fact]
    public void An_option_is_walked_to_by_Down_from_the_marked_row_and_entered_only_once_the_mark_is_on_it()
    {
        var screen = CodexQuestionScreen.Read(Opened(), Size).Screen!;
        var (plan, problem) = CodexQuestionPlanner.Option(Size, screen, "Large");
        Assert.Null(problem);
        Assert.Equal(("size", "Large"), (plan!.Id, Assert.Single(plan.Expected)));
        var sends = plan.Keys.Sends;
        Assert.Equal(2, sends.Count);
        // One Down, only while the prompt reads exactly as read and nothing is under it.
        Assert.Equal((KeyPlan.Down, false), (sends[0].Text, sends[0].Enter));
        Assert.Equal(screen.Rows, sends[0].Expect);
        // Enter alone, only once the mark is on the chosen row and every other row is unchanged.
        Assert.Equal(("", true), (sends[1].Text, sends[1].Enter));
        Assert.Equal(Opened(marked: 1).Skip(3).Take(8).Select(r => r.TrimEnd(' ')), sends[1].Expect!.Select(r => r.Text));

        static bool Holds(KeySend send, List<string> rows) =>
            send.Expect!.All(e => e.Row < rows.Count && rows[e.Row].TrimEnd(' ') == e.Text) && send.Checks!.All(c => c.Passes(rows));
        Assert.True(Holds(sends[0], Opened()));
        Assert.False(Holds(sends[0], Opened(marked: 1)));
        Assert.True(Holds(sends[1], Opened(marked: 1)));
        // The walk did not land (still on the first row), or went past: no Enter.
        Assert.False(Holds(sends[1], Opened()));
        Assert.False(Holds(sends[1], Opened(marked: 2)));
        // Something drawn under the prompt (an approval, say): nothing is typed.
        Assert.False(Holds(sends[0], With(r => r.Add("  › 1. Yes, proceed (y)"))));
        Assert.False(Holds(sends[1], With(r => r.Add("  › 1. Yes, proceed (y)"), marked: 1)));
    }

    // The list wraps, and a digit submits at once: so the walk is some Downs counted from where the mark is, and no plan
    // ever holds anything but Down and Enter.
    [Theory]
    [InlineData(0, "Small", 0)]
    [InlineData(0, "Large", 1)]
    [InlineData(1, "Small", 2)]
    [InlineData(2, "Small", 1)]
    [InlineData(2, "Large", 2)]
    [InlineData(1, "Large", 0)]
    public void The_walk_is_counted_from_the_marked_row_round_the_wrapping_list_and_never_uses_a_digit(int marked, string label, int downs)
    {
        var screen = CodexQuestionScreen.Read(Opened(marked), Size).Screen!;
        var plan = CodexQuestionPlanner.Option(Size, screen, label).Plan!;
        Assert.Equal(downs, plan.Keys.Sends.Sum(s => s.Text.Length / KeyPlan.Down.Length));
        Assert.All(plan.Keys.Sends, s => Assert.True(s.Text.Replace(KeyPlan.Down, "").Length == 0, "only Down is ever typed"));
        Assert.Equal(1, plan.Keys.Sends.Count(s => s.Enter));
        Assert.True(plan.Keys.Sends[^1].Enter);
        // The Enter goes in the attach that checks it, with no sleep after those checks.
        Assert.Equal(0, plan.Keys.Sends[^1].EnterDelayMs);
        Assert.DoesNotContain(plan.Keys.Sends, s => s.Text.Any(char.IsDigit));
    }

    [Fact]
    public void What_is_not_one_of_the_questions_own_options_is_not_planned()
    {
        var screen = CodexQuestionScreen.Read(Opened(), Size).Screen!;
        Assert.Contains("not one of the question's options", CodexQuestionPlanner.Option(Size, screen, "Medium").Problem);
        // Codex's own last row is its free text, which this plan does not answer.
        Assert.Contains("not one of the question's options", CodexQuestionPlanner.Option(Size, screen, CodexQuestionForm.None).Problem);
    }

    public static TheoryData<string, List<string>> Unrecognised => new()
    {
        { "the notes row is open (captured)", With(r => { r.Insert(10, "  › Add notes"); r.Insert(11, ""); r[12] = "  tab or esc to clear notes | enter to submit answer"; }, marked: 2) },
        { "no row is marked (captured, after Backspace in the list)", With(r => { r[6] = "    1. Small              compact"; r[10] = "  enter to submit answer | esc to interrupt"; }) },
        { "two rows are marked", With(r => r[7] = "  › 2. Large              roomy") },
        { "an option reads differently", With(r => r[7] = "    2. Huge               roomy") },
        { "an option is only the start of another label", With(r => r[7] = "    2. Larger             roomy") },
        { "the options are in another order", With(r => (r[6], r[7]) = ("  › 1. Large              roomy", "    2. Small              compact")) },
        { "Codex's own last row is missing", With(r => r.RemoveAt(8)) },
        { "it is one question of several", With(r => r[3] = "  Question 1/2 (2 unanswered)") },
        { "the question reads differently", With(r => r[4] = "  Which colour should the banner be?") },
        { "the footer is another prompt's", With(r => r[10] = "  Press enter to confirm or esc to cancel") },
        { "something is drawn under the footer", With(r => r.Add("  › 1. Yes, proceed (y)")) },
        { "the screen holds nothing of it", ["› Ask Codex to do anything", "", "  GPT-6.1-Sol default · ~\\repo", "  ? for shortcuts"] },
    };

    [Theory, MemberData(nameof(Unrecognised))]
    public void A_screen_that_is_not_the_prompt_as_captured_is_never_typed_into(string what, List<string> rows)
    {
        var (screen, problem) = CodexQuestionScreen.Read(rows, Size);
        Assert.True(screen is null && problem is not null, what);
        Assert.Contains("answer at the machine", problem);
    }

    static string Line(object payload) => JsonSerializer.Serialize(new { timestamp = "2026-12-16T21:36:00.000Z", type = "response_item", payload });
    static string Event(object payload) => JsonSerializer.Serialize(new { timestamp = "2026-12-16T21:36:00.000Z", type = "event_msg", payload });

    [Fact]
    public void The_rollout_is_read_for_the_call_by_its_id_and_for_what_Codex_recorded_or_the_turn_ending_after_it()
    {
        var path = Path.Combine(Path.GetTempPath(), "ab-codex-q-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            // As captured: the arguments and the output are JSON strings.
            File.WriteAllLines(path,
            [
                Line(new { type = "function_call", name = "request_user_input", arguments = """{"questions":[{"id":"other","question":"Another?","options":["A"]}]}""", call_id = "call_other" }),
                Line(new { type = "function_call_output", call_id = "call_other", output = """{"answers":{"other":{"answers":["A"]}}}""" }),
                Line(new { type = "function_call", name = "request_user_input", arguments = Arguments, call_id = "call_size" }),
            ]);
            var asked = CodexQuestionRollout.Find(path, "call_size");
            Assert.True(asked.Readable);
            Assert.Equal("size", CodexQuestionForm.Read(asked.Arguments!.Value).Ask!.Id);
            Assert.Null(asked.Answers);
            Assert.False(asked.Ended);

            File.AppendAllLines(path, [Line(new { type = "function_call_output", call_id = "call_size", output = """{"answers":{"size":{"answers":["None of the above","user_note: medium, please"]}}}""" })]);
            var answered = CodexQuestionRollout.Since(path, "call_size", asked.ScannedTo);
            Assert.Equal(["None of the above", "user_note: medium, please"], answered.Answers!["size"]);
            // Never another call's record, and never the async tool of the similar name.
            Assert.Null(CodexQuestionRollout.Find(path, "call_missing").Arguments);
            File.AppendAllLines(path, [Line(new { type = "function_call", name = "request_user_input_async", arguments = Arguments, call_id = "call_async" })]);
            Assert.Null(CodexQuestionRollout.Find(path, "call_async").Arguments);

            // Interrupted at the machine, with nothing recorded for it.
            File.AppendAllLines(path, [Line(new { type = "function_call", name = "request_user_input", arguments = Arguments, call_id = "call_two" })]);
            var open = CodexQuestionRollout.Find(path, "call_two");
            File.AppendAllLines(path, [Event(new { type = "turn_aborted", reason = "interrupted" })]);
            var gone = CodexQuestionRollout.Since(path, "call_two", open.ScannedTo);
            Assert.True(gone.Ended);
            Assert.Null(gone.Answers);
            // A turn's end that names the call id (its last message quotes it) still ends it.
            File.AppendAllLines(path, [Line(new { type = "function_call", name = "request_user_input", arguments = Arguments, call_id = "call_three" })]);
            var third = CodexQuestionRollout.Find(path, "call_three");
            File.AppendAllLines(path, [Event(new { type = "task_complete", last_agent_message = "call_three" })]);
            Assert.True(CodexQuestionRollout.Since(path, "call_three", third.ScannedTo).Ended);
            // Answers that are not strings are not what Codex records: they match nothing, never coerced to a label.
            File.AppendAllLines(path,
            [
                Line(new { type = "function_call", name = "request_user_input", arguments = Arguments, call_id = "call_four" }),
                Line(new { type = "function_call_output", call_id = "call_four", output = """{"answers":{"size":{"answers":[true]},"colour":{"answers":[123]}}}""" }),
            ]);
            Assert.Empty(CodexQuestionRollout.Find(path, "call_four").Answers!);
            Assert.False(CodexQuestionRollout.Find(Path.Combine(Path.GetTempPath(), "ab-no-such-rollout.jsonl"), "call_size").Readable);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void The_call_is_marked_in_the_file_it_was_found_in_so_one_put_in_its_place_before_any_later_read_is_not_read_as_it()
    {
        var path = Path.Combine(Path.GetTempPath(), "ab-codex-q-" + Guid.NewGuid().ToString("N") + ".jsonl");
        var other = path + ".b";
        try
        {
            File.WriteAllLines(path, [Line(new { type = "function_call", name = "request_user_input", arguments = Arguments, call_id = "call_A" })]);
            var mark = new JsonlMark();
            var asked = CodexQuestionRollout.Find(path, "call_A", mark);
            Assert.NotNull(asked.Arguments);
            // Another rollout, the same length and question under another call id, put in its place before anything else reads it.
            File.WriteAllLines(other, [Line(new { type = "function_call", name = "request_user_input", arguments = Arguments, call_id = "call_B" })]);
            File.Move(other, path, overwrite: true);
            var late = mark.Copy();
            Assert.False(CodexQuestionRollout.Since(path, "call_A", asked.ScannedTo, mark).Readable);
            Assert.True(mark.Replaced);
            Assert.False(CodexQuestionRollout.Since(path, "call_A", asked.ScannedTo, late).Readable);
        }
        finally { File.Delete(path); File.Delete(other); }
    }

    [Fact]
    public void An_answer_is_delivered_only_when_Codex_recorded_exactly_it_for_this_questions_id()
    {
        var screen = CodexQuestionScreen.Read(Opened(), Size).Screen!;
        var plan = CodexQuestionPlanner.Option(Size, screen, "Large").Plan!;
        static Dictionary<string, IReadOnlyList<string>> Recorded(string id, params string[] answers) => new() { [id] = answers };
        Assert.True(CodexQuestionVerifier.Check(plan, Recorded("size", "Large")).Matched);
        Assert.False(CodexQuestionVerifier.Check(plan, Recorded("size", "Small")).Matched);
        Assert.False(CodexQuestionVerifier.Check(plan, Recorded("size", "Large", "user_note: but smaller")).Matched);
        Assert.False(CodexQuestionVerifier.Check(plan, Recorded("colour", "Large")).Matched);
        Assert.False(CodexQuestionVerifier.Check(plan, new Dictionary<string, IReadOnlyList<string>>()).Matched);
    }
}
