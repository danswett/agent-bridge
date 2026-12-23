using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Copilot;
using Xunit;

// #7947: the box an open Copilot "Other" takes its words in, and the sends into it. The screens are the rows read from live
// Copilot CLI 1.0.103 and 1.0.128 prompts on Dec 16 (throwaway sessions, 120 columns); the two versions draw them alike.
public class CopilotOtherBoxTests
{
    const string Ask = """{"message":"Which colour should the banner be?","requestedSchema":{"properties":{"colour":{"type":"string","enum":["Red","Blue","Green"]}}}}""";
    static readonly CopilotForm Form = CopilotPlannerTests.Ask(Ask).Form;
    static readonly string Rule = new('─', 120);
    const int BoxRow = 14;

    // As captured after Down once per option: the Other row is a label, and the session's own prompt row takes the words.
    static List<string> Open(string box = "❯ Type your answer...") =>
    [
        " ○ Asking user Which colour should the banner be?",
        "",
        Rule,
        " Copilot needs information.",
        " Which colour should the banner be?",
        "",
        " colour:",
        "   Red",
        "   Blue",
        "   Green",
        " ❯ Other (type your answer below)",
        "",
        " ↑/↓ select · enter accept · ctrl+d decline · esc cancel",
        Rule,
        Rule,
        box,
        Rule,
    ];

    static (int Row, ScreenCheck Kind, string Column) Shape(ScreenRowCheck check) => (check.Row, check.Kind, string.Join(",", check.Values));

    static List<string> With(Action<List<string>> change, string box = "❯ Type your answer...") { var rows = Open(box); change(rows); return rows; }

    [Fact]
    public void The_box_is_found_as_captured_and_is_empty_only_with_the_placeholder_and_the_cursor_at_its_first_cell()
    {
        var box = CopilotFormScreen.OpenOther(Open(), Form, new ScreenCell(2, BoxRow + 1));
        Assert.NotNull(box);
        Assert.Equal((BoxRow + 1, "Type your answer...", true, new ScreenCell(2, BoxRow + 1), 118), (box!.Row, box.Text, box.Empty, box.Start, box.Width));
        // Held to the window's top through the field's heading, the Other label, the key hints, the three rules and the box row, as read.
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 10, 12, 13, 14, 15, 16], box.Held.Select(r => r.Row));
        Assert.Equal(" Which colour should the banner be?", box.Held[4].Text);
        Assert.Equal(" ❯ Other (type your answer below)", box.Held[7].Text);
        Assert.Equal("❯ Type your answer...", box.Held[11].Text);
    }

    // The captured cursor columns, the same in 1.0.103 and 1.0.128: 2 empty; 21 with those very words typed; 3 after one space; 8 after "violet".
    [Theory]
    [InlineData("❯ Type your answer...", 21, "Type your answer...")]
    [InlineData("❯", 3, "")]
    [InlineData("❯ violet", 8, "violet")]
    [InlineData("❯ violet", 2, "violet")]
    public void A_draft_a_space_or_words_are_never_an_empty_box_whatever_the_row_reads(string row, int column, string text)
    {
        var box = CopilotFormScreen.OpenOther(Open(row), Form, new ScreenCell(column, BoxRow + 1));
        Assert.Equal((text, false), (box!.Text, box.Empty));
        Assert.Contains("already typed", CopilotPlanner.OtherWords(box, "violet").Problem);
    }

    [Fact]
    public void Without_a_cursor_or_with_it_on_another_row_the_placeholder_proves_nothing()
    {
        Assert.False(CopilotFormScreen.OpenOther(Open(), Form, null)!.Empty);
        Assert.False(CopilotFormScreen.OpenOther(Open(), Form, new ScreenCell(2, BoxRow))!.Empty);
        Assert.False(CopilotFormScreen.OpenOther(Open(), Form, new ScreenCell(2, 0))!.Empty);
    }

    public static TheoryData<string, List<string>> NotThisBox => new()
    {
        { "Other is not open (its row is still an option)", With(r => r[10] = "   Other (type your answer)") },
        { "the selection is on an option", With(r => { r[10] = "   Other (type your answer)"; r[9] = " ❯ Green"; }) },
        { "something is drawn under the box", With(r => r.Add("  ❯ 1. Yes")) },
        { "the 1.0.105 rail box", With(r => { r[14] = "╻" + new string('▄', 119); r[15] = "┃ Type your answer..."; r[16] = "╹" + new string('▀', 119); }) },
        { "no rule between the form and the box", With(r => r[14] = "") },
        { "the box row does not start with the pointer", Open("> Type your answer...") },
        { "the box's text was cut", Open("❯ Type your ans…") },
        { "the box's text fills the row (it may have wrapped)", Open("❯ " + new string('x', 118)) },
        { "the question reads differently", With(r => r[4] = " Which size should the banner be?") },
        { "the field is headed differently", With(r => r[6] = " size:") },
        { "the form is not on screen", With(r => r.RemoveRange(2, 11)) },
    };

    [Theory, MemberData(nameof(NotThisBox))]
    public void A_screen_that_is_not_the_captured_layout_is_no_box(string what, List<string> rows)
    {
        Assert.True(CopilotFormScreen.OpenOther(rows, Form, new ScreenCell(2, BoxRow + 1)) is null, what);
    }

    [Fact]
    public void A_form_of_several_fields_or_of_no_option_list_has_no_other_box()
    {
        var two = CopilotPlannerTests.Ask("""{"message":"m","requestedSchema":{"properties":{"colour":{"type":"string","enum":["Red","Blue","Green"]},"size":{"type":"string","enum":["S","L"]}}}}""").Form;
        Assert.Null(CopilotFormScreen.OpenOther(Open(), two, new ScreenCell(2, BoxRow + 1)));
    }

    [Fact]
    public void A_box_whose_key_hints_changed_after_it_was_read_takes_neither_send()
    {
        var box = CopilotFormScreen.OpenOther(Open(), Form, new ScreenCell(2, BoxRow + 1))!;
        var words = CopilotPlanner.OtherWords(box, "violet").Send!;
        var submit = CopilotPlanner.OtherSubmit(box, "violet")!;
        static bool Holds(KeySend send, List<string> rows, ScreenCell cursor) =>
            send.Expect!.All(e => e.Row < rows.Count && rows[e.Row].TrimEnd(' ') == e.Text) && send.Checks!.All(c => c.Passes(rows, cursor));
        const string NoAccept = " ↑/↓ select · ctrl+d decline · esc cancel";
        Assert.False(Holds(words, With(r => r[12] = NoAccept), new(2, BoxRow + 1)));
        Assert.False(Holds(submit, With(r => r[12] = NoAccept, "❯ violet"), new(8, BoxRow + 1)));
    }

    [Fact]
    public void The_words_are_typed_only_into_the_empty_box_as_read_and_Enter_goes_only_once_the_box_reads_as_them()
    {
        var box = CopilotFormScreen.OpenOther(Open(), Form, new ScreenCell(2, BoxRow + 1))!;
        var (words, problem) = CopilotPlanner.OtherWords(box, "  violet,\tplease \r\n");
        Assert.Null(problem);
        // No Enter with the words; held to the form's rows as read, to the cursor at the box's first cell and to nothing under the box.
        Assert.Equal(("violet, please", false, 300), (words!.Text, words.Enter, words.PauseAfterMs));
        Assert.Equal(box.Held, words.Expect);
        Assert.Equal([(BoxRow + 1, ScreenCheck.CursorAt, "2"), (BoxRow + 3, ScreenCheck.BlankFrom, "")], words.Checks!.Select(Shape));

        var submit = CopilotPlanner.OtherSubmit(box, "  violet,\tplease \r\n")!;
        // Enter straight after its checks: the paste's pause was taken after the words.
        Assert.Equal(("", true, 0), (submit.Text, submit.Enter, submit.EnterDelayMs));
        Assert.Equal("❯ violet, please", submit.Expect!.Single(r => r.Row == BoxRow + 1).Text);
        Assert.Equal(box.Held.Where(r => r.Row != BoxRow + 1), submit.Expect!.Where(r => r.Row != BoxRow + 1));
        // The caret straight after the fourteen cells typed.
        Assert.Equal([(BoxRow + 1, ScreenCheck.CursorAt, "16"), (BoxRow + 3, ScreenCheck.BlankFrom, "")], submit.Checks!.Select(Shape));

        // Replayed against the screens: each send holds on its own screen and not on the other's.
        static bool Holds(KeySend send, List<string> rows, ScreenCell cursor) =>
            send.Expect!.All(e => e.Row < rows.Count && rows[e.Row].TrimEnd(' ') == e.Text) && send.Checks!.All(c => c.Passes(rows, cursor));
        var typed = Open("❯ violet, please");
        Assert.True(Holds(words, Open(), new(2, BoxRow + 1)));
        Assert.False(Holds(words, Open(), new(21, BoxRow + 1)));
        Assert.False(Holds(words, typed, new(16, BoxRow + 1)));
        Assert.True(Holds(submit, typed, new(16, BoxRow + 1)));
        Assert.False(Holds(submit, Open(), new(2, BoxRow + 1)));
        // The words typed in front of a draft, or half of them, is not the answer: no Enter.
        Assert.False(Holds(submit, Open("❯ violet, pleaseType your answer..."), new(16, BoxRow + 1)));
        Assert.False(Holds(submit, Open("❯ violet, pleas"), new(15, BoxRow + 1)));
        Assert.False(Holds(submit, typed, new(15, BoxRow + 1)));
        // Between the sends, a replacement prompt (another question or field heading) or anything drawn under the box stops either.
        foreach (var send in new[] { words, submit })
        {
            var cursor = send == words ? new ScreenCell(2, BoxRow + 1) : new ScreenCell(16, BoxRow + 1);
            var box0 = send == words ? "❯ Type your answer..." : "❯ violet, please";
            Assert.False(Holds(send, With(r => r[4] = " Which size should the banner be?", box0), cursor));
            Assert.False(Holds(send, With(r => r[6] = " size:", box0), cursor));
            Assert.False(Holds(send, With(r => r.Add("  ❯ 1. Yes"), box0), cursor));
        }
        // A permission prompt drawn right above the form's top rule between the sends stops either (#8009 review): Locate refuses
        // that screen, so the rows above the form are held too.
        foreach (var send in new[] { words, submit })
        {
            var cursor = send == words ? new ScreenCell(2, BoxRow + 1) : new ScreenCell(16, BoxRow + 1);
            var box0 = send == words ? "❯ Type your answer..." : "❯ violet, please";
            Assert.False(Holds(send, With(r => { r[0] = " ❯ 1. Yes"; r[1] = "   2. No"; }, box0), cursor));
        }
        // No Enter for a box that was not proved empty.
        Assert.Null(CopilotPlanner.OtherSubmit(CopilotFormScreen.OpenOther(Open("❯ violet"), Form, new ScreenCell(8, BoxRow + 1))!, "violet"));
    }

    [Fact]
    public void The_caret_is_counted_in_cells_and_words_that_cannot_be_read_back_are_refused()
    {
        var box = CopilotFormScreen.OpenOther(Open(), Form, new ScreenCell(2, BoxRow + 1))!;
        // Four characters, four cells: the caret straight after them. (A CJK word was counted here once, two cells each; such a
        // word is now refused, below: its width is known, but nothing is typed on a width table any more.)
        Assert.Equal((BoxRow + 1, ScreenCheck.CursorAt, "6"), CopilotPlanner.OtherSubmit(box, "café")!.Checks!.Select(Shape).First());
        foreach (var bad in new[] { "", " \t ", new string('x', 118), "é", "vio​let" })
        {
            Assert.Contains("cannot be read back", CopilotPlanner.OtherWords(box, bad).Problem);
            Assert.Null(CopilotPlanner.OtherSubmit(box, bad));
        }
        Assert.Null(CopilotPlanner.OtherWords(box, new string('x', 116)).Problem);
        // 117 cells put the caret on the row's last column, still inside it.
        Assert.Null(CopilotPlanner.OtherWords(box, new string('x', 117)).Problem);
        Assert.Equal((BoxRow + 1, ScreenCheck.CursorAt, "119"), CopilotPlanner.OtherSubmit(box, new string('x', 117))!.Checks!.Select(Shape).First());
    }

    // The same defect a review found in Claude's Other (#7986, P1 at c85306dff), found here by looking for it: the width came
    // from Composer.Cells, whose table of wide ranges is partial, so a two-cell character it does not list (a watch, an
    // umbrella, a hot beverage, the angle brackets) counted as one, the words were typed, and only the Enter's check stopped
    // it. Now a character is typed only where it is proved one cell wide by its block; the rest is refused before the words.
    [Fact]
    public void A_character_not_proved_one_cell_wide_is_refused_before_the_words_are_typed()
    {
        var box = CopilotFormScreen.OpenOther(Open(), Form, new ScreenCell(2, BoxRow + 1))!;
        foreach (var bad in new[] { "⌚", "☔", "☕", "〈x〉", "at 5 ⌚", "日本", "ＡBC", "ok ✅", "שלום", "a→b", "ｶﾅ", "violet 🎨" })
        {
            Assert.Contains("cannot be read back", CopilotPlanner.OtherWords(box, bad).Problem);
            Assert.Null(CopilotPlanner.OtherSubmit(box, bad));
        }
        foreach (var plain in new[] { "café über naïve", "γαλάζιο", "синий", "it’s “navy” – dark…", "5 € or £5" })
        {
            Assert.Null(CopilotPlanner.OtherWords(box, plain).Problem);
            Assert.NotNull(CopilotPlanner.OtherSubmit(box, plain));
        }
    }
}
