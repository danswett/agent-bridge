using System.Text.Json;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Claude;
using AgentBridge.Protocol;
using Xunit;

// #7947: a person's own words for Claude Code's AskUserQuestion. The screens are the rows read from a live Claude Code
// 2.1.340 prompt on Dec 16 (a throwaway session, 120x45), with only the folder's path replaced.
public class ClaudeOtherTests
{
    const string Question = "Which colour should the banner be?";
    static readonly ClaudeField Colour = new(Question, false, ["Red", "Blue", "Green"]);
    static readonly string Rule = new('─', 118);

    // As the prompt opened: the selection on the first option, the footer offering to select.
    static List<string> Opened() =>
    [
        " ▐▛███▛█   Claude Code v2.1.340",
        "▝▜██████▀  Haiku 5.5 · Claude Ultra",
        " ▝▝   ▝▝   ~\\scratch\\capture",
        "",
        "> Capture test. Call the AskUserQuestion tool now with exactly one question: question 'Which colour should the banner",
        "  be?', header 'Colour', multiSelect false, options Red (description 'warm'), Blue (description 'calm'), Green",
        "",
        Rule,
        "  Ask · Colour",
        "",
        "  " + Question,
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

    static List<string> With(Action<List<string>> change) { var rows = Opened(); change(rows); return rows; }

    static AnswerRequest Own(string words, string name = Question) => new()
    {
        Id = "s1", Request = Guid.NewGuid().ToString("D"), Question = "toolu_1",
        Fields = new Dictionary<string, JsonElement> { [name] = JsonSerializer.SerializeToElement(new { other = words }) },
    };

    // Found by the live end-to-end run (Dec 16): Claude Code 2.1.341, a day after 2.1.340, writes its footer in lower case
    // ("enter to select", "enter to submit", "esc to cancel"). Matched by case, the prompt was not found and every answer of
    // your own was refused. Both spellings are the same prompt, and each send's checks hold on either.
    [Theory]
    [InlineData("  ↑/↓ to navigate · Enter to select · Esc to cancel", "  ↑/↓ to navigate · Enter to submit · ctrl+g to edit in Notepad · Esc to cancel")]
    [InlineData("  ↑/↓ to navigate · enter to select · esc to cancel", "  ↑/↓ to navigate · enter to submit · ctrl+g to edit in Notepad · esc to cancel")]
    public void The_prompt_is_the_same_prompt_whichever_case_its_footer_is_written_in(string selecting, string submitting)
    {
        var opened = With(r => r[19] = selecting);
        var (screen, problem) = ClaudeOther.Read(opened, Colour);
        Assert.Null(problem);
        var sends = ClaudeOther.Plan(new([Colour]), Own("violet"), screen!).Plan!.Keys.Sends;
        static bool Holds(KeySend send, List<string> rows) =>
            (send.Expect ?? []).All(e => e.Row < rows.Count && rows[e.Row].TrimEnd(' ') == e.Text) && (send.Checks ?? []).All(c => c.Passes(rows));
        var moved = With(r => { r[11] = "    1. Red"; r[17] = "  > 4. Type something else"; r[19] = submitting; });
        var typed = With(r => { r[11] = "    1. Red"; r[17] = "  > 4. violet"; r[19] = submitting; });
        Assert.True(Holds(sends[0], opened));
        Assert.True(Holds(sends[1], moved));
        Assert.True(Holds(sends[2], typed));
        // Still only on the row that submits: with the footer offering to select, in either case, no words and no Enter.
        Assert.False(Holds(sends[1], With(r => { r[11] = "    1. Red"; r[17] = "  > 4. Type something else"; r[19] = selecting; })));
        Assert.False(Holds(sends[2], With(r => { r[11] = "    1. Red"; r[17] = "  > 4. violet"; r[19] = selecting; })));
    }

    [Fact]
    public void The_prompt_is_found_as_it_was_captured_with_its_free_text_row_and_footer()
    {
        var (screen, problem) = ClaudeOther.Read(Opened(), Colour);
        Assert.Null(problem);
        Assert.Equal((17, 19, "  > "), (screen!.OtherRow, screen.FooterRow, screen.Marked));
        // From the question's own row to the footer, exactly as read.
        Assert.Equal((10, "  " + Question), (screen.Rows[0].Row, screen.Rows[0].Text));
        Assert.Equal(Enumerable.Range(10, 10), screen.Rows.Select(r => r.Row));
        Assert.Equal("    4. Type something else", screen.Rows.Single(r => r.Row == 17).Text);
    }

    [Fact]
    public void The_words_go_in_three_sends_each_held_to_the_screen_and_Claude_should_record_them_as_the_answer()
    {
        var (screen, _) = ClaudeOther.Read(Opened(), Colour);
        var (plan, problem) = ClaudeOther.Plan(new([Colour]), Own("  violet,\tplease \r\n"), screen!);
        Assert.Null(problem);
        Assert.Equal([(Question, "violet, please")], plan!.Fields);
        var sends = plan.Keys.Sends;
        Assert.Equal(3, sends.Count);

        // 1. Down once per option, only while the whole prompt still reads as it was read.
        Assert.Equal((KeyPlan.Down + KeyPlan.Down + KeyPlan.Down, false), (sends[0].Text, sends[0].Enter));
        Assert.Equal(screen!.Rows, sends[0].Expect);
        // 2. The words, never with a control character, only once the free-text row is selected and the footer submits.
        Assert.Equal(("violet, please", false), (sends[1].Text, sends[1].Enter));
        Assert.Equal([new ScreenRow(10, "  " + Question), new ScreenRow(17, "  > 4. Type something else")], sends[1].Expect);
        // 3. Enter alone, only once that row reads as the words.
        Assert.Equal(("", true), (sends[2].Text, sends[2].Enter));
        Assert.Equal([new ScreenRow(10, "  " + Question), new ScreenRow(17, "  > 4. violet, please")], sends[2].Expect);

        // The screen as captured after each step passes the next send's checks; the step before it does not.
        var moved = With(r => { r[11] = "    1. Red"; r[17] = "  > 4. Type something else"; r[19] = "  ↑/↓ to navigate · Enter to submit · ctrl+g to edit in Notepad · Esc to cancel"; });
        var typed = With(r => { r[11] = "    1. Red"; r[17] = "  > 4. violet, please"; r[19] = moved[19]; });
        static bool Holds(KeySend send, List<string> rows) =>
            (send.Expect ?? []).All(e => e.Row < rows.Count && rows[e.Row].TrimEnd(' ') == e.Text) && (send.Checks ?? []).All(c => c.Passes(rows));
        Assert.True(Holds(sends[0], Opened()));
        Assert.False(Holds(sends[0], moved));
        Assert.True(Holds(sends[1], moved));
        Assert.False(Holds(sends[1], Opened()));
        Assert.True(Holds(sends[2], typed));
        Assert.False(Holds(sends[2], moved));
        // Half the words on the row, or more than them, is not the answer: no Enter.
        Assert.False(Holds(sends[2], With(r => { r[17] = "  > 4. violet, pleas"; r[19] = moved[19]; })));
        Assert.False(Holds(sends[2], With(r => { r[17] = "  > 4. violet, please do"; r[19] = moved[19]; })));
        // Another question in the same layout, asked in its place, is not answered.
        Assert.False(Holds(sends[1], With(r => { r[10] = "  Which colour should the border be?"; r[11] = "    1. Red"; r[17] = "  > 4. Type something else"; r[19] = moved[19]; })));
        Assert.False(Holds(sends[2], With(r => { r[10] = "  Which colour should the border be?"; r[11] = "    1. Red"; r[17] = "  > 4. violet, please"; r[19] = moved[19]; })));
        // The words are never in the log.
        Assert.DoesNotContain("violet", plan.Keys.Describe());
    }

    public static TheoryData<string, Action<List<string>>> Unrecognised => new()
    {
        { "the selection has moved off the first option", r => { r[11] = "    1. Red"; r[13] = "  > 2. Blue"; } },
        { "the free-text row is already selected", r => { r[11] = "    1. Red"; r[17] = "  > 4. Type something else"; } },
        { "there is no free-text row", r => r.RemoveAt(17) },
        { "an option reads differently", r => r[13] = "    2. Navy" },
        { "the options are in another order", r => (r[13], r[15]) = (r[15], r[13]) },
        { "a description is numbered like an option", r => r[12] = "    2. Blue" },
        { "the question's text is not on one row", r => { r[10] = "  Which colour should the"; r.Insert(11, "  banner be?"); } },
        { "something stands between the question and its first option", r => r.Insert(11, "  (choose one)") },
        { "the footer is another prompt's", r => r[19] = "  Enter to confirm · Esc to cancel" },
        { "the footer is missing", r => r.RemoveRange(18, 3) },
        { "the screen holds nothing of it", r => r.RemoveRange(8, r.Count - 8) },
    };

    [Theory, MemberData(nameof(Unrecognised))]
    public void A_screen_that_is_not_the_prompt_as_captured_is_never_typed_into(string what, Action<List<string>> change)
    {
        var (screen, problem) = ClaudeOther.Read(With(change), Colour);
        Assert.True(screen is null && problem is not null, what);
        Assert.Contains("answer at the machine", problem);
    }

    [Fact]
    public void Only_one_question_of_one_choice_takes_words_and_only_words_that_can_be_read_back()
    {
        var screen = ClaudeOther.Read(Opened(), Colour).Screen! with { CodePage = new(437, 1) };
        // A list of several choices is drawn with boxes ([ ] Red), so this screen is not it.
        Assert.Contains("answer at the machine", ClaudeOther.Read(Opened(), Colour with { Multi = true }).Problem);
        Assert.Contains("by itself", ClaudeOther.Plan(new([Colour, new("Which size?", false, ["Small", "Large"])]), Own("violet"), screen!).Problem);
        Assert.Contains("no answer of your own", ClaudeOther.Plan(new([Colour with { Multi = true }]), Own("violet"), screen!).Problem);
        Assert.Contains("empty", ClaudeOther.Plan(new([Colour]), Own(" \t\r\n "), screen!).Problem);
        Assert.Contains("no answer of your own", ClaudeOther.Plan(new([Colour]), Own("violet", "Another question?"), screen!).Problem);
        Assert.Contains("longer than 64", ClaudeOther.Plan(new([Colour]), Own(new string('x', ClaudeOther.MaxWords + 1)), screen!).Problem);
        Assert.Null(ClaudeOther.Plan(new([Colour]), Own(new string('x', ClaudeOther.MaxWords)), screen!).Problem);
        // #7986 review, P1 (both families): the doc promised every character one cell wide, refused before any key, and the
        // check was by category only, so a word two cells wide to a character was typed and left for the read-back to stop.
        // CJK, a fullwidth letter and a wide symbol are each two cells; all are refused here, before a key.
        // The last is one character of two cells and two UTF-16 units, so its cells equal its length: refused as a surrogate pair.
        foreach (var wide in new[] { "日本", "ＡBC", "ok ✅", "😀" })
        {
            Assert.Contains("cannot be checked", ClaudeOther.Plan(new([Colour]), Own(wide), screen!).Problem);
        }
        // #7986 review at c85306dff, P1 (GPT): the width was still counted from a partial table, which took these two-cell
        // characters of the basic plane for one cell each, so their keys were sent and only the read-back stopped it: a watch,
        // an umbrella, a hot beverage, and the two angle brackets.
        foreach (var missed in new[] { "⌚", "☔", "☕", "〈", "〉", "at 5 ⌚", "〈x〉" })
        {
            Assert.Contains("cannot be checked", ClaudeOther.Plan(new([Colour]), Own(missed), screen!).Problem);
        }
        // So nothing is admitted by a width table at all: only scripts known to hold no wide character, and of those nothing that
        // takes no cell. Everything else is refused, whatever its width is (most of these are one cell; that is not proved here).
        foreach (var unproved in new[] { "שלום", "สวัส", "a→b", "✓ done", "А҃", "ｶﾅ", "①" })
        {
            Assert.Contains("cannot be checked", ClaudeOther.Plan(new([Colour]), Own(unproved), screen!).Problem);
        }
        // A soft hyphen or a no-break space never reaches the check as itself: whatever the words are made of before it
        // (InjectableText), what is typed holds neither.
        foreach (var odd in new[] { "x­y", "x y" })
        {
            var (plan, problem) = ClaudeOther.Plan(new([Colour]), Own(odd), screen!);
            Assert.True(problem is not null || !plan!.Fields[0].Answer.Any(c => c is '­' or ' '), odd);
        }
        // What is accepted is exactly one cell to a character, so the row's text after typing is as long as the words: Latin with
        // its accents, Greek, Cyrillic, and the dashes and quotes a keyboard or a phone puts in.
        foreach (var plain in new[] { "café über naïve", "Ærø Łódź ß", "γαλάζιο", "синий", "it’s “navy” – dark…", "5 € or £5" })
        {
            Assert.Null(ClaudeOther.Plan(new([Colour]), Own(plain), screen!).Problem);
        }
        // A zero-width space, a direction override, half a pair, a combining accent, and a whole emoji (two cells wide).
        foreach (var hidden in new[] { "vio​let", "vio‮let", "violet\uD83D", "é", "violet 🎨" })
        {
            Assert.Contains("cannot be checked", ClaudeOther.Plan(new([Colour]), Own(hidden), screen!).Problem);
        }
        // An option's own text given as words is still typed as words: the record is the same either way.
        Assert.Equal("Red", ClaudeOther.Plan(new([Colour]), Own("Red"), screen!).Plan!.Fields[0].Answer);
    }

    // #42: a list of several choices, as walk C read it from a live Claude Code 2.1.351 (issue #42, 120x45).
    const string Pets = "Pick pets";
    static readonly ClaudeField PetsField = new(Pets, true, ["Cat", "Dog"]);

    static List<string> Listed() =>
    [
        Rule,
        "  Ask · Pets",
        "",
        "  " + Pets,
        "  > 1. [ ] Cat",
        "         Independent, low-maintenance",
        "    2. [ ] Dog",
        "         Social, needs walks",
        "    3. [ ] Type something else",
        "       Submit",
        "",
        "  ↑/↓ to navigate · space to toggle · esc to cancel",
        "",
    ];

    static List<string> Listed(Action<List<string>> change) { var rows = Listed(); change(rows); return rows; }

    static AnswerRequest Picked(params object[] items) => new()
    {
        Id = "s1", Request = Guid.NewGuid().ToString("D"), Question = "toolu_1",
        Fields = new Dictionary<string, JsonElement> { [Pets] = JsonSerializer.SerializeToElement(items) },
    };

    const string OnOther = "  ↑/↓ to navigate · enter to confirm · ctrl+g to edit in Notepad · esc to cancel";

    [Fact]
    public void A_list_of_several_choices_ticks_its_options_then_takes_the_words_then_submits_each_step_held_to_its_row()
    {
        Assert.True(ClaudeOther.Asked(new([PetsField]), Picked("Dog", new { other = "a goldfish" })));
        Assert.False(ClaudeOther.Asked(new([PetsField]), Picked("Dog")));
        var (screen, problem) = ClaudeOther.Read(Listed(), PetsField);
        Assert.Null(problem);
        Assert.Equal([4, 6], screen!.OptionRows);
        Assert.Equal((8, 9, 11), (screen.OtherRow, screen.SubmitRow, screen.FooterRow));

        var (plan, refused) = ClaudeOther.Plan(new([PetsField]), Picked(new { other = "a goldfish" }, "Dog"), screen);
        Assert.Null(refused);
        Assert.True(plan!.SubmitsDirectly);
        // Claude's record: ticked labels in list order, then the words.
        Assert.Equal([(Pets, "Dog, a goldfish")], plan.Fields);
        Assert.Equal([KeyPlan.Down, " ", KeyPlan.Down, "a goldfish", "", ""], plan.Keys.Sends.Select(s => s.Text));
        static bool Holds(KeySend send, List<string> rows) =>
            (send.Expect ?? []).All(e => e.Row < rows.Count && rows[e.Row].TrimEnd(' ') == e.Text) && (send.Checks ?? []).All(c => c.Passes(rows));
        var s = plan.Keys.Sends;
        var onDog = Listed(r => { r[4] = "    1. [ ] Cat"; r[6] = "  > 2. [ ] Dog"; });
        var dogTicked = Listed(r => { r[4] = "    1. [ ] Cat"; r[6] = "  > 2. [√] Dog"; });
        var onOther = Listed(r => { r[4] = "    1. [ ] Cat"; r[6] = "    2. [√] Dog"; r[8] = "  > 3. [ ] Type something else"; r[11] = OnOther; });
        var typed = Listed(r => { r[4] = "    1. [ ] Cat"; r[6] = "    2. [√] Dog"; r[8] = "  > 3. [√] a goldfish"; r[11] = OnOther; });
        var onSubmit = Listed(r => { r[4] = "    1. [ ] Cat"; r[6] = "    2. [√] Dog"; r[8] = "    3. [√] a goldfish"; r[9] = "  >    Submit"; r[11] = "  ↑/↓ to navigate · enter to confirm · esc to cancel"; });
        Assert.True(Holds(s[0], Listed()));
        Assert.True(Holds(s[1], onDog));
        Assert.False(Holds(s[1], dogTicked));
        Assert.True(Holds(s[2], dogTicked));
        Assert.False(Holds(s[2], onDog));
        Assert.True(Holds(s[3], onOther));
        Assert.False(Holds(s[3], Listed(r => { r[8] = "  > 3. [ ] Type something else"; })));
        Assert.True(Holds(s[4], typed));
        Assert.False(Holds(s[4], Listed(r => { r[8] = "  > 3. [√] a goldfis"; r[11] = OnOther; })));
        // Another list in the same layout, asked in its place, takes neither the words nor their Enter (#9124 review).
        Assert.False(Holds(s[3], Listed(r => { r[3] = "  Which pets do you want to rehome?"; r[4] = "    1. [ ] Cat"; r[6] = "    2. [√] Dog"; r[8] = "  > 3. [ ] Type something else"; r[11] = OnOther; })));
        Assert.False(Holds(s[4], Listed(r => { r[3] = "  Which pets do you want to rehome?"; r[4] = "    1. [ ] Cat"; r[6] = "    2. [√] Dog"; r[8] = "  > 3. [√] a goldfish"; r[11] = OnOther; })));
        Assert.True(Holds(s[5], onSubmit));
        Assert.False(Holds(s[5], typed));
        // #9102 review, Q16: Enter on Submit sends whatever is ticked then, so a tick or the words changed at the machine in
        // the gap since they were typed hold it back.
        Assert.False(Holds(s[5], Listed(r => { r[4] = "    1. [√] Cat"; r[6] = "    2. [√] Dog"; r[8] = "    3. [√] a goldfish"; r[9] = "  >    Submit"; r[11] = "  ↑/↓ to navigate · enter to confirm · esc to cancel"; })));
        Assert.False(Holds(s[5], Listed(r => { r[4] = "    1. [ ] Cat"; r[6] = "    2. [ ] Dog"; r[8] = "    3. [√] a goldfish"; r[9] = "  >    Submit"; r[11] = "  ↑/↓ to navigate · enter to confirm · esc to cancel"; })));
        Assert.False(Holds(s[5], Listed(r => { r[4] = "    1. [ ] Cat"; r[6] = "    2. [√] Dog"; r[8] = "    3. [√] a goldfis"; r[9] = "  >    Submit"; r[11] = "  ↑/↓ to navigate · enter to confirm · esc to cancel"; })));
        Assert.False(Holds(s[5], Listed(r => { r[3] = "  Which pets do you want to rehome?"; r[4] = "    1. [ ] Cat"; r[6] = "    2. [√] Dog"; r[8] = "    3. [√] a goldfish"; r[9] = "  >    Submit"; r[11] = "  ↑/↓ to navigate · enter to confirm · esc to cancel"; })));
        Assert.DoesNotContain("goldfish", plan.Keys.Describe());
    }

    [Fact]
    public void A_list_of_several_choices_takes_words_alone_and_refuses_words_its_record_could_not_tell_apart()
    {
        var (screen, _) = ClaudeOther.Read(Listed(), PetsField);
        var (plan, _) = ClaudeOther.Plan(new([PetsField]), Picked(new { other = "a goldfish" }), screen!);
        Assert.Equal([(Pets, "a goldfish")], plan!.Fields);
        Assert.Equal([KeyPlan.Down, KeyPlan.Down, "a goldfish", "", ""], plan.Keys.Sends.Select(s => s.Text));
        Assert.Equal((Pets, "Cat, Dog, fish"), ClaudeOther.Expected(new([PetsField]), Picked("Dog", "Cat", new { other = "fish" }))!.Fields[0]);
        Assert.Contains("comma", ClaudeOther.Plan(new([PetsField]), Picked(new { other = "fish, birds" }), screen!).Problem);
        Assert.Contains("reads as one of the options", ClaudeOther.Plan(new([PetsField]), Picked("Cat", new { other = "Dog" }), screen!).Problem);
        Assert.Contains("only one", ClaudeOther.Plan(new([PetsField]), Picked(new { other = "fish" }, new { other = "bird" }), screen!).Problem);
        Assert.Contains("not one of the choices", ClaudeOther.Plan(new([PetsField]), Picked("Hamster", new { other = "fish" }), screen!).Problem);
        // #8063 holds for a list of several choices too: its words are typed on the same kind of row.
        Assert.Contains("East Asian", ClaudeOther.Plan(new([PetsField]), Picked(new { other = "café" }), screen! with { CodePage = new(932, 2) }).Problem);
        Assert.Null(ClaudeOther.Plan(new([PetsField]), Picked(new { other = "a goldfish" }), screen! with { CodePage = new(932, 2) }).Problem);
        // A label holding a comma makes the record ambiguous, as it does for ticks alone.
        var commas = new ClaudeField(Pets, true, ["Cat, small", "Dog"]);
        Assert.Contains(Pets, ClaudeOther.Expected(new([commas]), Picked("Dog", new { other = "fish" }))!.Ambiguous!);
    }

    public static TheoryData<string, Action<List<string>>> UnrecognisedList => new()
    {
        { "an option is already ticked", r => r[6] = "    2. [√] Dog" },
        { "there is no Submit row", r => r.RemoveAt(9) },
        { "Submit is selected", r => r[9] = "  >    Submit" },
        { "the footer does not toggle", r => r[11] = "  ↑/↓ to navigate · enter to select · esc to cancel" },
        { "the options have no boxes", r => { r[4] = "  > 1. Cat"; r[6] = "    2. Dog"; } },
    };

    [Theory, MemberData(nameof(UnrecognisedList))]
    public void A_list_of_several_choices_not_as_captured_is_never_typed_into(string what, Action<List<string>> change)
    {
        var (screen, problem) = ClaudeOther.Read(Listed(change), PetsField);
        Assert.True(screen is null && problem is not null, what);
    }

    // #42 part b: a form of several questions, as walk B read it from a live Claude Code 2.1.351 (issue #42, 120x45).
    static readonly ClaudeField Size = new("Pick a size", false, ["Small", "Large"]) { Header = "Size" };
    static readonly ClaudeField Toppings = new("Pick toppings", true, ["Cheese", "Ham", "Olives"]) { Header = "Toppings" };
    static readonly ClaudeForm Pizza = new([Size, Toppings]);
    const string Switching = "  ↑/↓ to navigate · ←/→ to switch · enter to select · esc to cancel";

    static List<string> Sizing(Action<List<string>>? change = null)
    {
        List<string> rows = [Rule, "  Ask  Size   Toppings   Submit", "", "  Pick a size", "  > 1. Small", "       Single serving", "    2. Large",
            "       Shares between two", "    3. Type something else", "", Switching];
        change?.Invoke(rows);
        return rows;
    }

    static List<string> Topping(Action<List<string>>? change = null)
    {
        List<string> rows = [Rule, "  Ask  Size √   Toppings   Submit", "", "  Pick toppings", "  > 1. [ ] Cheese", "           Mozzarella base", "    2. [ ] Ham",
            "           Sliced cured ham", "    3. [ ] Olives", "           Black olives", "    4. [ ] Type something else", "       Next", "",
            "  ↑/↓ to navigate · ←/→ to switch · space to toggle · esc to cancel"];
        change?.Invoke(rows);
        return rows;
    }

    static List<string> Reviewed(string toppings = "Cheese, extra basil", Action<List<string>>? change = null)
    {
        List<string> rows = [Rule, "  Ask  Size √   Toppings √   Submit", "", "  Size:      medium-ish", "  Toppings:  " + toppings, "", "  > 1. Submit answers",
            "    2. Cancel", "", Switching];
        change?.Invoke(rows);
        return rows;
    }

    static AnswerRequest Ordered(object size, object toppings) => new()
    {
        Id = "s1", Request = Guid.NewGuid().ToString("D"), Question = "toolu_1",
        Fields = new Dictionary<string, JsonElement> { [Size.Name] = JsonSerializer.SerializeToElement(size), [Toppings.Name] = JsonSerializer.SerializeToElement(toppings) },
    };

    static bool Held(KeySend send, List<string> rows) =>
        (send.Expect ?? []).All(e => e.Row < rows.Count && rows[e.Row].TrimEnd(' ') == e.Text) && (send.Checks ?? []).All(c => c.Passes(rows));

    [Fact]
    public void A_form_with_words_is_typed_a_question_at_a_time_then_submitted_from_its_review_each_send_held_to_the_screen_then()
    {
        var answer = Ordered(new { other = "medium-ish" }, new object[] { "Cheese", new { other = "extra basil" } });
        Assert.True(ClaudeOther.Asked(Pizza, answer));
        var (plan, refused) = ClaudeOther.Form(Pizza, answer);
        Assert.Null(refused);
        Assert.True(plan!.SubmitsDirectly);
        Assert.Empty(plan.Keys.Sends);
        Assert.Equal([("Pick a size", "medium-ish"), ("Pick toppings", "Cheese, extra basil")], plan.Fields);

        var size = ClaudeOther.Step(Pizza, answer, 0, Sizing()).Keys!.Sends;
        Assert.Equal([KeyPlan.Down + KeyPlan.Down, "medium-ish", ""], size.Select(s => s.Text));
        const string Submitting = "  ↑/↓ to navigate · enter to submit · ctrl+g to edit in Notepad · esc to cancel";
        Assert.True(Held(size[0], Sizing()));
        Assert.True(Held(size[1], Sizing(r => { r[4] = "    1. Small"; r[8] = "  > 3. Type something else"; r[10] = Submitting; })));
        Assert.True(Held(size[2], Sizing(r => { r[4] = "    1. Small"; r[8] = "  > 3. medium-ish"; r[10] = Submitting; })));
        Assert.False(Held(size[2], Sizing(r => { r[4] = "    1. Small"; r[8] = "  > 3. medium"; r[10] = Submitting; })));

        // The list's free-text row has Next under it in a form, not Submit, and its Enter goes on to the review.
        var tops = ClaudeOther.Step(Pizza, answer, 1, Topping()).Keys!.Sends;
        Assert.Equal([" ", KeyPlan.Down, KeyPlan.Down, KeyPlan.Down, "extra basil", "", ""], tops.Select(s => s.Text));
        const string Confirming = "  ↑/↓ to navigate · enter to confirm · ctrl+g to edit in Notepad · esc to cancel";
        Assert.True(Held(tops[4], Topping(r => { r[4] = "    1. [√] Cheese"; r[10] = "  > 4. [ ] Type something else"; r[13] = Confirming; })));
        Assert.True(Held(tops[5], Topping(r => { r[4] = "    1. [√] Cheese"; r[10] = "  > 4. [√] extra basil"; r[13] = Confirming; })));
        Assert.False(Held(tops[4], Topping(r => { r[3] = "  Pick sauces"; r[4] = "    1. [√] Cheese"; r[10] = "  > 4. [ ] Type something else"; r[13] = Confirming; })));
        Assert.False(Held(tops[5], Topping(r => { r[3] = "  Pick sauces"; r[4] = "    1. [√] Cheese"; r[10] = "  > 4. [√] extra basil"; r[13] = Confirming; })));
        Assert.True(Held(tops[6], Topping(r => { r[4] = "    1. [√] Cheese"; r[10] = "    4. [√] extra basil"; r[11] = "  >    Next"; r[13] = "  ↑/↓ to navigate · enter to confirm · esc to cancel"; })));
        // Next is held to every row as answered too (#9102 review, Q16): a tick changed at the machine in the gap is never sent.
        Assert.False(Held(tops[6], Topping(r => { r[4] = "    1. [√] Cheese"; r[6] = "    2. [√] Ham"; r[10] = "    4. [√] extra basil"; r[11] = "  >    Next"; r[13] = "  ↑/↓ to navigate · enter to confirm · esc to cancel"; })));
        Assert.False(Held(tops[6], Topping(r => { r[10] = "    4. [√] extra basil"; r[11] = "  >    Next"; r[13] = "  ↑/↓ to navigate · enter to confirm · esc to cancel"; })));
        Assert.False(Held(tops[6], Topping(r => { r[3] = "  Pick sauces"; r[4] = "    1. [√] Cheese"; r[10] = "    4. [√] extra basil"; r[11] = "  >    Next"; r[13] = "  ↑/↓ to navigate · enter to confirm · esc to cancel"; })));
        Assert.Contains("answer at the machine", ClaudeOther.Step(Pizza, answer, 1, Sizing()).Problem);

        // The review's Enter is the form's submit: only while it reads each answer back as Claude will record it.
        var review = Assert.Single(ClaudeOther.Step(Pizza, answer, 2, Reviewed()).Keys!.Sends);
        Assert.True(review.Enter);
        Assert.True(Held(review, Reviewed()));
        // And it is held to those rows as it goes (#9125 review, Q34): an answer changed at the machine in the gap is never submitted.
        Assert.False(Held(review, Reviewed("Cheese")));
        Assert.False(Held(review, Reviewed(change: r => r[3] = "  Size:      large")));
        Assert.Contains("finish it at the machine", ClaudeOther.Step(Pizza, answer, 2, Reviewed("Cheese")).Problem);
        Assert.Contains("finish it at the machine", ClaudeOther.Step(Pizza, answer, 2, Reviewed("Not answered")).Problem);
        Assert.Contains("finish it at the machine", ClaudeOther.Step(Pizza, answer, 2, Reviewed(change: r => { r[6] = "    1. Submit answers"; r[7] = "  > 2. Cancel"; })).Problem);
        Assert.Contains("finish it at the machine", ClaudeOther.Step(Pizza, answer, 2, Topping()).Problem);
    }

    [Fact]
    public void A_forms_plain_choice_is_selected_on_its_own_row_and_a_form_it_cannot_read_back_is_refused_before_a_key()
    {
        var answer = Ordered("Large", new object[] { new { other = "extra basil" } });
        Assert.Equal([("Pick a size", "Large"), ("Pick toppings", "extra basil")], ClaudeOther.Form(Pizza, answer).Plan!.Fields);
        var size = ClaudeOther.Step(Pizza, answer, 0, Sizing()).Keys!.Sends;
        Assert.Equal([(KeyPlan.Down, false), ("", true)], size.Select(s => (s.Text, s.Enter)));
        Assert.True(Held(size[1], Sizing(r => { r[4] = "    1. Small"; r[6] = "  > 2. Large"; })));
        Assert.False(Held(size[1], Sizing()));
        Assert.False(Held(size[1], Sizing(r => { r[3] = "  Pick a crust"; r[4] = "    1. Small"; r[6] = "  > 2. Large"; })));

        // A list with no words of its own steps past its free-text row and is held, at Next, to every row as answered.
        var plain = Ordered(new { other = "medium-ish" }, new object[] { "Ham" });
        var tops = ClaudeOther.Step(Pizza, plain, 1, Topping()).Keys!.Sends;
        Assert.Equal([KeyPlan.Down, " ", KeyPlan.Down, KeyPlan.Down, KeyPlan.Down, ""], tops.Select(s => s.Text));
        const string Confirming = "  ↑/↓ to navigate · enter to confirm · esc to cancel";
        Assert.True(Held(tops[5], Topping(r => { r[4] = "    1. [ ] Cheese"; r[6] = "    2. [√] Ham"; r[11] = "  >    Next"; r[13] = Confirming; })));
        Assert.False(Held(tops[5], Topping(r => { r[4] = "    1. [ ] Cheese"; r[6] = "    2. [√] Ham"; r[8] = "    3. [√] Olives"; r[11] = "  >    Next"; r[13] = Confirming; })));
        Assert.False(Held(tops[5], Topping(r => { r[4] = "    1. [ ] Cheese"; r[6] = "    2. [√] Ham"; r[10] = "    4. [√] Type something else"; r[11] = "  >    Next"; r[13] = Confirming; })));
        Assert.Contains("no header", ClaudeOther.Form(new([Size, Toppings with { Header = null }]), answer).Problem);
        // A header of only spaces reads back as nothing, and two questions with one header read back as each other (#9124 review).
        Assert.Contains("no header", ClaudeOther.Form(new([Size, Toppings with { Header = "   " }]), answer).Problem);
        Assert.Contains("same header", ClaudeOther.Form(new([Size, Toppings with { Header = Size.Header }]), answer).Problem);
        Assert.Contains("same header", ClaudeOther.Form(new([Size, Toppings with { Header = " " + Size.Header + " " }]), answer).Problem);
        // A step outside the form is refused before a key, never thrown.
        Assert.Contains("no step", ClaudeOther.Step(Pizza, answer, -1, Sizing()).Problem);
        Assert.Contains("no step", ClaudeOther.Step(Pizza, answer, 3, Sizing()).Problem);
        Assert.Contains("at least one", ClaudeOther.Form(Pizza, Ordered(new { other = "medium-ish" }, Array.Empty<object>())).Problem);
        Assert.Contains("unanswered", ClaudeOther.Form(Pizza, Own("medium-ish", Size.Name)).Problem);
        Assert.Contains("not one of the choices", ClaudeOther.Form(Pizza, Ordered("Huge", new object[] { new { other = "basil" } })).Problem);
        Assert.Contains("comma", ClaudeOther.Form(Pizza, Ordered("Large", new object[] { new { other = "basil, oil" } })).Problem);
        // A list's answer reading as the review's placeholder for an empty list could not be told from one cleared (#9125 review).
        Assert.Contains("Not answered", ClaudeOther.Form(Pizza, Ordered("Large", new object[] { new { other = "Not answered" } })).Problem);
        // Ticks whose joined answer reads the same as another choice ("Cheese" and "Ham", or "Cheese, Ham") could not be told
        // apart on the review, so such a form is refused at its first step, before a key (#9125 review, P2).
        var joined = new ClaudeForm([Size, Toppings with { Options = ["Cheese", "Ham", "Cheese, Ham"] }]);
        Assert.Contains("joined together", ClaudeOther.Step(joined, answer, 0, Sizing()).Problem);
    }

    // #8063: a console in an East Asian code page may draw an East Asian Ambiguous character (much of the Latin, Greek and
    // Cyrillic admitted above, and the dashes and quotes) two cells wide. There only printable ASCII is admitted, the rest
    // refused before any key; in a Western or UTF-8 console, or one whose code page is not known, the words are admitted as
    // before (an unknown page is not refused: the read-back still stops a wrong submit there, Eng R7b on the design).
    [Theory]
    [InlineData(932, 2)]
    [InlineData(936, 2)]
    [InlineData(949, 2)]
    [InlineData(950, 2)]
    [InlineData(1361, 2)]
    [InlineData(932, 1)]
    public void In_an_East_Asian_code_page_only_printable_ASCII_is_typed_and_the_rest_is_refused_before_any_key(int page, int maxCharSize)
    {
        var read = ClaudeOther.Read(Opened(), Colour).Screen!;
        var screen = read with { CodePage = new(page, maxCharSize) };
        {
            foreach (var ambiguous in new[] { "café", "Ω", "синий", "it’s", "a – b", "5 €", "°", "×" })
            {
                var (plan, problem) = ClaudeOther.Plan(new([Colour]), Own(ambiguous), screen!);
                Assert.Null(plan);
                Assert.Contains("East Asian", problem);
                Assert.Contains("answer at the machine", problem);
            }
            Assert.Equal("navy blue, #2 (dark)", ClaudeOther.Plan(new([Colour]), Own("navy blue, #2 (dark)"), screen!).Plan!.Fields[0].Answer);
        }
        foreach (var western in new ConsoleCodePage?[] { new(437, 1), new(1252, 1), new(65001, 4), null })
        {
            Assert.Null(ClaudeOther.Plan(new([Colour]), Own("café Ω синий it’s – 5 €"), read with { CodePage = western }).Problem);
        }
    }

    // The worker's line, after the rows: taken only when it is exactly "codepage <page> <max char size>"; anything else is no
    // code page, and so not known.
    [Theory]
    [InlineData("codepage 437 1", 437, 1)]
    [InlineData("codepage 65001 4", 65001, 4)]
    [InlineData("codepage 932 2", 932, 2)]
    [InlineData("codepage 437", null, null)]
    [InlineData("codepage 437 1 x", null, null)]
    [InlineData("codepage -437 1", null, null)]
    [InlineData("codepage 0 1", null, null)]
    [InlineData("codepage 437 0", null, null)]
    [InlineData("codepage x 1", null, null)]
    [InlineData("codepage  437 1", null, null)]
    public void The_workers_code_page_line_is_taken_only_when_it_is_well_formed(string line, int? page, int? maxCharSize) =>
        Assert.Equal(page is null ? null : new ConsoleCodePage(page.Value, maxCharSize!.Value), ConsoleCodePage.Parse(line));
}
