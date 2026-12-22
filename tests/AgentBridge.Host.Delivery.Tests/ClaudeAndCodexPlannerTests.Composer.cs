using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.AgentReplies;
using AgentBridge.Protocol;
using Xunit;

// Claude's input box under a top rule that carries a label (#4791). The shape is read from a
// person's screenshots of one session, not from a captured screen: no real one is in the repo.
public partial class ClaudeAndCodexPlannerTests
{
    static readonly string Plain = new('─', 60);
    static string Labeled(string label, int lead = 7) => $"{new string('─', lead)} {label} ─";
    const string Status = "  ⏵⏵ bypass permissions on · 1 monitor · ↓ to manage";

    static string[] Box(string top, string input = "> ", string? bottom = null, params string[] below) =>
        ["● Done.", "", top, input, bottom ?? Plain, .. below.Length == 0 ? [Status] : below];

    [Fact]
    public void A_box_under_an_unlabeled_or_a_labeled_top_rule_is_found_empty_whatever_the_status_line_says()
    {
        foreach (var (top, labeled) in new[] { (Plain, false), (Labeled("fix the login bug"), true), (Labeled("x", 100) + "──   ", true), (Labeled(new string('n', 60)), true) })
        {
            var box = ClaudeComposer.Find(Box(top));
            Assert.NotNull(box);
            Assert.Equal((true, "", labeled), (box.Empty, box.Content, box.Labeled));
            Assert.Equal([2, 3, 4], box.Rows.Select(r => r.Row));
        }
    }

    [Fact]
    public void Words_typed_under_a_labeled_rule_are_read_as_a_box_that_is_not_empty()
    {
        var box = ClaudeComposer.Find(Box(Labeled("fix the login bug"), "> half a thought"));
        Assert.Equal((false, "half a thought", true), (box!.Empty, box.Content, box.Labeled));
    }

    // #8003 cursor (Fable's measurements, Claude Code 2.1.340): on the box's first cell the box is empty whatever it shows;
    // anywhere else in it something is typed, even a lone space; outside the box, or in a box of two rows, it decides nothing.
    [Theory]
    [InlineData("> Try \"fix lint errors\"", 2, 3, true, "")]
    [InlineData("> Try \"fix lint errors\"", 27, 3, false, "Try \"fix lint errors\"")]
    [InlineData(">  ", 3, 3, false, "")]
    [InlineData(">  ", 2, 3, true, "")]
    [InlineData("> words", 2, 0, false, "words")]
    [InlineData(">", 5, 5, true, "")]
    // #8328 review (P1): at Home, only Claude's own hint reads empty; a person's draft with the caret moved Home stays theirs.
    [InlineData("> private draft", 2, 3, false, "private draft")]
    [InlineData("> Try \"fix\" later", 2, 3, false, "Try \"fix\" later")]
    [InlineData("> Press up to edit queued messages", 2, 3, true, "")]
    public void The_cursor_tells_Claudes_suggestion_from_typed_words(string input, int column, int row, bool empty, string content)
    {
        var box = ClaudeComposer.Find(Box(Plain, input), cursor: new ScreenCell(column, row))!;
        Assert.Equal((empty, content), (box.Empty, box.Content));
        var checks = box.ForHandoff(AgentKind.Claude, Box(Plain, input), requireIdle: true).Checks!;
        Assert.Equal(empty && input.Length > 1, checks.Any(c => c.Kind == ScreenCheck.CursorAt));
    }

    [Fact]
    public void A_cursor_home_in_a_box_of_two_rows_is_not_read_as_empty()
    {
        string[] rows = ["● Done.", "", Plain, "> first line", "  second line", Plain, Status];
        Assert.False(ClaudeComposer.Find(rows, cursor: new ScreenCell(2, 3))!.Empty);
    }

    [Theory]
    [InlineData("file_name", "file_ name", false)]
    [InlineData("a b", "a\nb", false)]
    [InlineData("abcdefghij", "abcdefg\n\nhij", false)]
    [InlineData("abcdefghij", "abcdefg\n hij", false)]
    [InlineData("abcdefg", "abcdefg\n", false)]
    [InlineData("abc", "abc\t", false)]
    [InlineData("abc", "abc\u00A0", false)]
    [InlineData("abc\tdefghi", "abc\ndefghi", false)]
    [InlineData("a\u0301bcdefghi", "a\u0301bcdef\nghi", false)]
    [InlineData("a\u00E9bcdefghi", "a\u00E9bcdef\nghi", true)]
    [InlineData("abc defghi", "abc\ndefghi", true)]
    [InlineData("abcdefghij", "abcdefg\nhij", true)]
    [InlineData("abc", "abc", true)]
    [InlineData("a\u00E9", "a\u00E9", true)]
    [InlineData("\u754C\u754C\u754C\u754C", "\u754C\u754C\u754C\n\u754C", true)]
    [InlineData("abcde\U0001F680x", "abcde\U0001F680\nx", true)]
    [InlineData("\u754C\u754C \u754C", "\u754C\u754C\n\u754C", false)]
    [InlineData("aaaa\u3248bx", "aaaa\u3248b\nx", false)][InlineData("aaaaa\U0001F44D\U0001F3FDx", "aaaaa\U0001F44D\n\U0001F3FDx", false)]
    [InlineData("abc", "abc", false, ">\t")]
    public void Handoff_readback_preserves_whitespace_and_accepts_only_geometry_proven_wraps(string words, string input, bool exact, string prompt = ">\u00A0")
    {
        var lines = input.Split('\n');
        var rule = new string('\u2500', 11);
        var box = ClaudeComposer.Find([rule, prompt + lines[0] + "   ", .. lines.Skip(1).Select(line => "  " + line), rule])!;
        Assert.Equal(exact, box.HoldsExactly(AgentKind.Claude, words));
    }

    // #8504: Claude Code 2.1.318 wraps its input with Bun.wrapAnsi(text, columns, {hard: true, trim: false}) and draws each
    // row as the text's own slice. The rows below are wrap-ansi 9's output for a framed agent mail at these widths. Where a
    // word fills a row exactly, the space after it opens the next row (77, 116, 150); a token longer than a row is cut (30).
    const string Framed = "[Slipgates \u00B7 from an agent on 42d7869e8aab26e1807b3994ca7276e5 \u00B7 session dbb2f8b5-6b84-4dcd-bda3-099e6efe2318 \u00B7 request 3ae0f855-cf3f-47ac-b25e-c552ed3124fd \u00B7 not typed by your user] Eng R5 -> SESSIONLIST R4: Reversal: ignore my stand-down, item N stays YOURS and is now P0.";

    [Theory]
    [InlineData(30, "[Slipgates \u00B7 from an agent on \n42d7869e8aab26e1807b3994ca7276\ne5 \u00B7 session dbb2f8b5-6b84-4dc\nd-bda3-099e6efe2318 \u00B7 request \n3ae0f855-cf3f-47ac-b25e-c552ed\n3124fd \u00B7 not typed by your \nuser] Eng R5 -> SESSIONLIST \nR4: Reversal: ignore my \nstand-down, item N stays YOURS\n and is now P0.")]
    [InlineData(76, "[Slipgates \u00B7 from an agent on 42d7869e8aab26e1807b3994ca7276e5 \u00B7 session \ndbb2f8b5-6b84-4dcd-bda3-099e6efe2318 \u00B7 request \n3ae0f855-cf3f-47ac-b25e-c552ed3124fd \u00B7 not typed by your user] Eng R5 -> \nSESSIONLIST R4: Reversal: ignore my stand-down, item N stays YOURS and is \nnow P0.")]
    [InlineData(77, "[Slipgates \u00B7 from an agent on 42d7869e8aab26e1807b3994ca7276e5 \u00B7 session \ndbb2f8b5-6b84-4dcd-bda3-099e6efe2318 \u00B7 request \n3ae0f855-cf3f-47ac-b25e-c552ed3124fd \u00B7 not typed by your user] Eng R5 -> \nSESSIONLIST R4: Reversal: ignore my stand-down, item N stays YOURS and is now\n P0.")]
    [InlineData(116, "[Slipgates \u00B7 from an agent on 42d7869e8aab26e1807b3994ca7276e5 \u00B7 session dbb2f8b5-6b84-4dcd-bda3-099e6efe2318 \u00B7 \nrequest 3ae0f855-cf3f-47ac-b25e-c552ed3124fd \u00B7 not typed by your user] Eng R5 -> SESSIONLIST R4: Reversal: ignore my\n stand-down, item N stays YOURS and is now P0.")]
    [InlineData(150, "[Slipgates \u00B7 from an agent on 42d7869e8aab26e1807b3994ca7276e5 \u00B7 session dbb2f8b5-6b84-4dcd-bda3-099e6efe2318 \u00B7 request \n3ae0f855-cf3f-47ac-b25e-c552ed3124fd \u00B7 not typed by your user] Eng R5 -> SESSIONLIST R4: Reversal: ignore my stand-down, item N stays YOURS and is now\n P0.")]
    public void Handoff_readback_holds_a_framed_mail_as_Claude_Code_wraps_it(int columns, string wrapped)
    {
        var lines = wrapped.Split('\n');
        var rule = new string('\u2500', columns + 4);
        var box = ClaudeComposer.Find(["\u25CF Done.", "", rule, "\u276F\u00A0" + lines[0], .. lines.Skip(1).Select(line => "  " + line), rule, "  ? for shortcuts"], reserved: Framed)!;
        Assert.True(box.Holds(Framed));
        Assert.True(box.HoldsExactly(AgentKind.Claude, Framed));
    }

    [Theory]
    [InlineData("abcdefg hij", "abcdefg\n hij", true)] // the space after a full row opens the next one
    [InlineData("abcdefg  hij", "abcdefg\n  hij", true)]
    [InlineData("abcdef  hij", "abcdef \n hij", true)] // the row above is full only with its own trailing space
    [InlineData("abcdef hij", "abcdef\n hij", false)] // not full: the space would have fit on the row above
    public void Handoff_readback_takes_a_wrapped_space_at_the_start_of_a_row_only_after_a_full_one(string words, string input, bool exact)
    {
        var lines = input.Split('\n');
        var rule = new string('\u2500', 11);
        var box = ClaudeComposer.Find([rule, ">\u00A0" + lines[0], .. lines.Skip(1).Select(line => "  " + line), rule])!;
        Assert.Equal(exact, box.HoldsExactly(AgentKind.Claude, words));
    }
    // #8742 review: Codex's continuation rows were read trimmed, so a person's newline and space inside an owned word read
    // back as a wrap and the Clear keys would erase that edit. With no proven Codex wrap geometry, a take-back is held to a
    // box whose words fill one row; a box spanning more rows is never claimed as only the host's.
    [Theory]
    [InlineData(new[] { "› journal envelope q1" }, true)]
    [InlineData(new[] { "› journal enve", "  lope q1" }, false)]
    [InlineData(new[] { "› journal enve", "   lope q1" }, false)]
    [InlineData(new[] { "› journal", "  envelope q1" }, false)]
    [InlineData(new[] { "› journal envelope\u00A0" }, false)] // #8537 review: a person's trailing non-ASCII space is not padding
    [InlineData(new[] { "› journal envelope\u2003" }, false)]
    [InlineData(new[] { "› journal envelope" }, true)]
    public void A_Codex_take_back_claims_only_a_one_row_box(string[] box, bool claimed)
    {
        var found = CodexComposer.Find(["• Done.", "", .. box, "", "  GPT-6.1-Sol default · ~\\repo · Fix it", ""])!;
        Assert.Equal(claimed, found.BeginsExactly(AgentKind.Codex, "journal envelope q1 words", 19));
    }

    // #8808: Codex's screen gives no width to prove a wrap by, so only ASCII padding is trimmed; a takeback refuses a second
    // row, and a handoff's readback steps over only ASCII spaces and newlines at one.
    [Theory]
    [InlineData("abc", "abc", true, true)]
    [InlineData("abc  ", "abc", true, true)]
    [InlineData("abc", "abc\u00A0", false, false)]
    [InlineData("abc", "abc\t", false, false)]
    [InlineData("abc def", "abc\ndef", true, false)]
    [InlineData("abc\ndef", "abc\ndef", true, false)]
    [InlineData("abc\u00A0def", "abc\ndef", false, false)]
    [InlineData("abc\tdef", "abc\ndef", false, false)]
    [InlineData("abc def", "abc\n\u00A0def", false, false)]
    public void Codex_readback_trims_only_padding_spaces_and_a_takeback_refuses_unproven_rows(string words, string input, bool holds, bool begins)
    {
        var lines = input.Split('\n');
        string[] rows = ["• Done.", "", "› " + lines[0] + "   ", .. lines.Skip(1).Select(line => "  " + line), "", "  gpt · ~\\p", "  tab to queue"];
        var box = CodexComposer.Find(rows, reserved: words)!;
        Assert.Equal((holds, begins), (box.HoldsExactly(AgentKind.Codex, words), box.BeginsExactly(AgentKind.Codex, words, words.Length)));
    }

    [Theory]
    [InlineData("────── name ─")] // six line characters lead, not seven
    [InlineData("─────── name")] // nothing closes it
    [InlineData("───────name ─")]
    [InlineData("─────── name─")]
    [InlineData("───────  name ─")]
    [InlineData("─────── name  ─")]
    [InlineData("───────   ─")]
    [InlineData("─────── a ─── b ─")]
    [InlineData("─────── │ ─")]
    [InlineData("─────── a\tb ─")]
    [InlineData(" ─────── name ─")] // indented, as the agent's own output is
    [InlineData("╭─────── name ─╮")]
    [InlineData("name ─────── name ─")]
    public void A_top_line_that_is_not_exactly_a_labeled_rule_finds_no_box(string top) => Assert.Null(ClaudeComposer.Find(Box(top)));

    [Theory]
    [InlineData(61)]
    [InlineData(200)]
    public void A_label_too_long_to_be_one_finds_no_box(int length) => Assert.Null(ClaudeComposer.Find(Box(Labeled(new string('n', length)))));

    [Theory]
    [InlineData("Esc to cancel")]
    [InlineData("Enter to select")]
    [InlineData("enter to CONFIRM")]
    public void Dialog_words_refuse_a_labeled_box_in_the_label_in_the_box_and_below_it(string words)
    {
        Assert.Null(ClaudeComposer.Find(Box(Labeled(words))));
        Assert.Null(ClaudeComposer.Find(Box(Labeled("name"), "> " + words)));
        Assert.Null(ClaudeComposer.Find(Box(Labeled("name"), below: ["", words])));
    }

    [Fact]
    public void A_labeled_rule_never_closes_a_box_so_two_of_them_find_none()
    {
        Assert.Null(ClaudeComposer.Find(Box(Plain, bottom: Labeled("name"))));
        Assert.Null(ClaudeComposer.Find(Box(Labeled("one"), bottom: Labeled("two"))));
        // The nearest rule above the bottom is the top; an earlier labeled one is only text.
        Assert.Equal([3, 4, 5], ClaudeComposer.Find([Labeled("old"), .. Box(Labeled("new"))])!.Rows.Select(r => r.Row));
    }

    [Fact]
    public void A_labeled_line_below_the_box_changes_nothing_under_a_plain_top_and_refuses_under_a_labeled_one()
    {
        Assert.False(ClaudeComposer.Find(Box(Plain, below: [Labeled("later"), Status]))!.Labeled);
        // Under a labeled top it could be the real box's own bottom, with this one left over above it.
        Assert.Null(ClaudeComposer.Find(Box(Labeled("name"), below: ["> a draft", Labeled("later")])));
    }

    [Fact]
    public void A_prompt_or_a_question_under_a_labeled_rule_is_not_the_input_box()
    {
        Assert.Null(ClaudeComposer.Find([Labeled("name"), " ☐ Color", "> 1. Red", Plain]));
        Assert.Null(ClaudeComposer.Find([Labeled("name"), "> 1. Yes", "  2. No", Plain, "Enter to select · Esc to cancel"]));
        Assert.Null(ClaudeComposer.Find([Labeled("name"), "> ", .. Enumerable.Repeat("  more", 12), Plain]));
    }
}
