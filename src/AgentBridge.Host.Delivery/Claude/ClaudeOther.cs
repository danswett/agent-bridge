using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery.Claude;

// #7947 (owner, Dec 16): a person's own words for Claude Code's AskUserQuestion, through the row the prompt draws
// after its last option. No field offered it before: the only known walk "overshoots the list by two rows and was
// never run against a real question, and a wrong walk answers in the person's name" (QuestionMapper). This is that
// walk as Claude Code 2.1.340 draws it, captured live (Dec 16, a throwaway session, 120x45):
//
//     Ask · Colour
//     Which colour should the banner be?
//     > 1. Red
//          warm
//       2. Blue
//          calm
//       3. Green
//          fresh
//       4. Type something else
//     ↑/↓ to navigate · Enter to select · Esc to cancel
//
// Down from the last option lands on the numbered row after it; there the footer says "Enter to submit" instead of
// "Enter to select"; the words typed replace the row's label in place ("> 4. violet"); Enter submits them, and the
// transcript records them as that question's answer. So every key has a row to be held to, and none goes blind.
//
// #42: a question asked by itself whose answer is a list of several choices draws each option with a box, the same
// free-text row, and a Submit row under it (Claude Code 2.1.351, captured live on #42, 120x45):
//
//     Pick pets
//     > 1. [ ] Cat
//            Independent, low-maintenance
//       2. [ ] Dog
//            Social, needs walks
//       3. [ ] Type something else
//          Submit
//     ↑/↓ to navigate · space to toggle · esc to cancel
//
// Space ticks the selected option in place ("> 1. [√] Cat"). On the free-text row the footer says "enter to confirm";
// the first character typed ticks the row's box and the words replace its label ("> 3. [√] a goldfish"); Enter there
// moves the selection to Submit, and Enter on Submit sends the answer, with no review screen. Claude records the ticked
// labels in list order and then the words, joined by ", ".
//
// The form as the screen shows it, for one question: its rows from the question's text to the footer exactly as read
// (Rows), which of them is the free-text row and which the footer, and for a list of several choices each option's row
// and the Submit row.
public sealed record ClaudeOtherScreen(IReadOnlyList<ScreenRow> Rows, int OtherRow, int FooterRow, string Marked)
{
    public IReadOnlyList<int> OptionRows { get; init; } = [];
    public int SubmitRow { get; init; } = -1;
    // The console's output code page from the same read; null when it is not known (#8063).
    public ConsoleCodePage? CodePage { get; init; }
}

public static partial class ClaudeOther
{
    // Words of the person's own: one line that fits the row at any width the prompt is usable at. A longer answer
    // was not captured (whether the row wraps or scrolls), so it is refused rather than typed and not read back.
    public const int MaxWords = 64;
    public const int MoveMs = 240;
    public const int WordsMs = 240;
    const string Label = "Type something else";
    const string Mark = "> ";
    const string Submit = "Submit";
    const string SubmitPad = "   ";
    const char Ticked = '\u221A';

    // The prompt on screen, or why it cannot be told: the question's own text on one row, each option in order as
    // "n. label" (a list of several choices: "n. [ ] label", none ticked; anything between two of them is that option's
    // description), the selection on the first option where the prompt opens, then "n+1. Type something else" (and, for
    // several choices, "Submit" under it), then the footer. Anything else is not this prompt as captured, and nothing is
    // typed into what cannot be recognised.
    public static (ClaudeOtherScreen? Screen, string? Problem) Read(IReadOnlyList<string> rows, ClaudeField field)
    {
        const string unseen = "Claude's question could not be found on its screen as the host knows it; answer at the machine";
        var box = field.Multi ? "[ ] " : "";
        var question = -1;
        for (var i = rows.Count - 1; i >= 0 && question < 0; i--) { if (rows[i].Trim(' ') == field.Name) { question = i; } }
        if (question < 0) { return (null, unseen); }
        var at = question + 1;
        string? marked = null;
        var optionRows = new List<int>();
        for (var n = 1; n <= field.Options.Count + 1; n++)
        {
            var text = $"{n.ToString(CultureInfo.InvariantCulture)}. {box}{(n <= field.Options.Count ? field.Options[n - 1] : Label)}";
            var found = false;
            for (; at < rows.Count && !found; at++)
            {
                var row = rows[at].TrimStart(' ');
                var selected = row.StartsWith(Mark, StringComparison.Ordinal);
                if ((selected ? row[Mark.Length..] : row).TrimEnd(' ') == text)
                {
                    // The prompt opens on its first option, and the walk counts from there.
                    if (selected != (n == 1)) { return (null, "Claude's question is not at its first option; answer at the machine"); }
                    if (n == 1) { marked = rows[at][..(rows[at].IndexOf(Mark, StringComparison.Ordinal) + Mark.Length)]; }
                    optionRows.Add(at);
                    found = true;
                }
                // A description is words under its option. A row numbered like an option, or the footer, where the
                // next option should be means the list is not the one asked.
                else if (n == 1 ? row.Length != 0 : Numbered().IsMatch(row) || row.Contains("esc to cancel", StringComparison.OrdinalIgnoreCase)) { return (null, unseen); }
            }
            if (!found) { return (null, unseen); }
        }
        var other = at - 1;
        optionRows.RemoveAt(optionRows.Count - 1);
        var submit = -1;
        if (field.Multi)
        {
            // A list of several choices has its Submit row straight under the free-text row, under no number.
            if (at >= rows.Count || rows[at].TrimEnd(' ') != new string(' ', marked!.Length) + SubmitPad + Submit) { return (null, unseen); }
            submit = at++;
        }
        for (; at < rows.Count && rows[at].Trim(' ').Length == 0; at++) { }
        // By words, not by case: 2.1.340 wrote "Enter to select · Esc to cancel", 2.1.341 "enter to select · esc to cancel" (seen live).
        // A list of several choices opens with "space to toggle" instead (2.1.351).
        if (at >= rows.Count || !rows[at].Contains(field.Multi ? "space to toggle" : "enter to select", StringComparison.OrdinalIgnoreCase) || !rows[at].Contains("esc to cancel", StringComparison.OrdinalIgnoreCase)) { return (null, unseen); }
        return (new([.. Enumerable.Range(question, at - question + 1).Select(i => new ScreenRow(i, rows[i].TrimEnd(' ')))], other, at, marked!) { OptionRows = optionRows, SubmitRow = submit }, null);
    }

    // The keys for the words, each send held to the screen:
    //   1. Down once per option, only while the prompt still reads exactly as it was read (so the selection is on the
    //      first option and nothing has moved);
    //   2. the words, only once the free-text row is the selected one and the footer offers to submit it;
    //   3. Enter, only once that row reads as the words typed, nothing more and nothing less.
    // A send whose rows do not hold types nothing, and the prompt is left as it was for the person at the machine.
    // A list of several choices (#42) walks its options one row at a time instead (MultiPlan).
    public static (ClaudePlan? Plan, string? Problem) Plan(ClaudeForm form, AnswerRequest answer, ClaudeOtherScreen screen)
    {
        var (field, ticked, words, problem) = Words(form, answer);
        if (field is null || words is null) { return (null, problem); }
        // A console in an East Asian code page may draw an East Asian Ambiguous character two cells wide, and much of what
        // OneCell admits is Ambiguous; there only printable ASCII is one cell for certain. Proved by the code page, never by a
        // table of which characters are Ambiguous (#8063). A code page not known keeps OneCell alone: the read-back, which
        // every send is held to, still stops a wrong submit there, and refusing every accent after a failed read would cost
        // the common case for a rare one.
        if (screen.CodePage is { EastAsian: true } && !words.All(c => c is >= ' ' and <= '~'))
        { return (null, $"\"{field.Name}\": Claude's console is in an East Asian code page, so only plain ASCII can be checked on its screen; answer at the machine"); }
        if (field.Multi) { return MultiPlan(field, ticked, words, screen); }
        var row = $"{screen.Marked}{(field.Options.Count + 1).ToString(CultureInfo.InvariantCulture)}. ";
        // Either case of the footer (above). There is no "contains, ignoring case" check, so the two spellings seen are named.
        ScreenRowCheck[] submits = [new(screen.FooterRow, ScreenCheck.WithAny, ["Enter to submit", "enter to submit"]), new(screen.FooterRow, ScreenCheck.WithNoneIgnoreCase, ["enter to select"])];
        KeySend[] sends =
        [
            new(string.Concat(Enumerable.Repeat(KeyPlan.Down, field.Options.Count)), false, 0, MoveMs, screen.Rows),
            new(words, false, 0, WordsMs, [new(screen.OtherRow, row + Label)], submits),
            new("", true, ClaudePlanner.FieldEnterDelayMs, ClaudePlanner.AfterFieldMs, [new(screen.OtherRow, row + words)], submits),
        ];
        return (new(new KeyPlan(sends), [(field.Name, words)]) { SubmitsDirectly = true }, null);
    }

    // A list of several choices, as walk C on #42 drove it, each send held to the row it acts on:
    //   1. for each option from the first: Space, if it is to be ticked, only while its row is the selected one and still
    //      unticked; then Down, only while its row is the selected one and ticked or not as the answer has it (the first
    //      send is held instead to the prompt exactly as it was read);
    //   2. the words, only once the free-text row is the selected one, unticked, and the footer offers "enter to confirm";
    //   3. Enter, only once that row reads as ticked and as the words typed, which moves the selection to Submit;
    //   4. Enter, only once Submit is the selected row under it and every option and the free-text row read ticked or not
    //      as the answer has them, the free-text row as the words (walk C, C4): Enter sends whatever is ticked then, so a
    //      tick changed at the machine in the gap is never sent as the answer (#9102 review, Q16).
    static (ClaudePlan? Plan, string? Problem) MultiPlan(ClaudeField field, IReadOnlySet<int> ticked, string words, ClaudeOtherScreen screen)
    {
        if (screen.SubmitRow < 0 || screen.OptionRows.Count != field.Options.Count) { return (null, "Claude's question could not be found on its screen as the host knows it; answer at the machine"); }
        var pad = new string(' ', screen.Marked.Length);
        string Row(int i, bool selected, bool tick, string label) =>
            $"{(selected ? screen.Marked : pad)}{(i + 1).ToString(CultureInfo.InvariantCulture)}. [{(tick ? Ticked : ' ')}] {label}";
        var sends = new List<KeySend>();
        IReadOnlyList<ScreenRow>? first = screen.Rows;
        for (var i = 0; i < field.Options.Count; i++)
        {
            var tick = ticked.Contains(i);
            if (tick)
            {
                sends.Add(new(" ", false, 0, ClaudePlanner.ToggleGapMs, first ?? [new(screen.OptionRows[i], Row(i, true, false, field.Options[i]))]));
                first = null;
            }
            sends.Add(new(KeyPlan.Down, false, 0, MoveMs, first ?? [new(screen.OptionRows[i], Row(i, true, tick, field.Options[i]))]));
            first = null;
        }
        var other = field.Options.Count;
        ScreenRowCheck[] confirms = [new(screen.FooterRow, ScreenCheck.WithAny, ["enter to confirm", "Enter to confirm"]), new(screen.FooterRow, ScreenCheck.WithNoneIgnoreCase, ["space to toggle"])];
        sends.Add(new(words, false, 0, WordsMs, [new(screen.OtherRow, Row(other, true, false, Label))], confirms));
        sends.Add(new("", true, ClaudePlanner.FieldEnterDelayMs, ClaudePlanner.AfterFieldMs, [new(screen.OtherRow, Row(other, true, true, words))], confirms));
        List<ScreenRow> sending = [.. field.Options.Select((label, i) => new ScreenRow(screen.OptionRows[i], Row(i, false, ticked.Contains(i), label)))];
        sending.Add(new(screen.OtherRow, Row(other, false, true, words)));
        sending.Add(new(screen.SubmitRow, screen.Marked + SubmitPad + Submit));
        sends.Add(new("", true, ClaudePlanner.FieldEnterDelayMs, ClaudePlanner.AfterFieldMs, sending, confirms));
        return (Recorded(field, ticked, words, new KeyPlan(sends)), null);
    }

    // Whether the answer is words of the person's own for a question asked by itself: what AnswerService sends this
    // way. Anything else (several questions) goes to ClaudePlanner, which refuses the words.
    public static bool Asked(ClaudeForm form, AnswerRequest answer) =>
        form.Fields is [var field] && answer.Fields is { } given && given.TryGetValue(field.Name, out var value)
        && (field.Multi ? value.ValueKind == JsonValueKind.Array && value.EnumerateArray().Any(IsOther) : IsOther(value));

    // What Claude should record for the words, with no keys: for an answer already typed that is read again later
    // (a resend, a restart), when there is no screen to plan from and nothing more to type.
    public static ClaudePlan? Expected(ClaudeForm form, AnswerRequest answer) =>
        Words(form, answer) is ({ } field, var ticked, { } words, _) ? Recorded(field, ticked, words, new KeyPlan([])) : null;

    // Claude records a list of several choices as the ticked labels in list order, then the words, joined by ", ".
    static ClaudePlan Recorded(ClaudeField field, IReadOnlySet<int> ticked, string words, KeyPlan keys) => field.Multi
        ? new(keys, [(field.Name, string.Join(", ", ticked.Order().Select(i => field.Options[i]).Append(words)))],
            ClaudePlanner.Joinable(field) ? new HashSet<string>(StringComparer.Ordinal) { field.Name } : null) { SubmitsDirectly = true }
        : new(keys, [(field.Name, words)]) { SubmitsDirectly = true };

    static bool IsOther(JsonElement value) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty("other", out _);

    static (ClaudeField? Field, IReadOnlySet<int> Ticked, string? Words, string? Problem) Words(ClaudeForm form, AnswerRequest answer)
    {
        var none = new SortedSet<int>();
        if (form.Fields is not [var field]) { return (null, none, null, "an answer of your own can be typed only into a question asked by itself; answer at the machine"); }
        var ticked = new SortedSet<int>();
        JsonElement? given = null;
        if (answer.Fields is not null && answer.Fields.TryGetValue(field.Name, out var value))
        {
            if (!field.Multi) { given = value; }
            else if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in value.EnumerateArray())
                {
                    if (IsOther(item))
                    {
                        if (given is not null) { return (null, none, null, $"\"{field.Name}\": only one answer of your own can be given"); }
                        given = item;
                        continue;
                    }
                    var index = item.ValueKind == JsonValueKind.String ? field.Options.ToList().IndexOf(item.GetString()!) : -1;
                    if (index < 0) { return (null, none, null, $"\"{field.Name}\": not one of the choices"); }
                    ticked.Add(index);
                }
            }
        }
        if (given is not { ValueKind: JsonValueKind.Object } asked || !asked.TryGetProperty("other", out var other) || other.ValueKind != JsonValueKind.String)
        { return (null, none, null, $"\"{field.Name}\": no answer of your own was given"); }
        var words = InjectableText.Flatten(InjectableText.Collapse(other.GetString()!));
        if (words.Length == 0) { return (null, none, null, $"\"{field.Name}\": the other answer is empty"); }
        if (words.Length > MaxWords) { return (null, none, null, $"\"{field.Name}\": an answer of your own longer than {MaxWords} characters cannot be checked on Claude's screen; shorten it, or answer at the machine"); }
        // Claude joins a list's answers with ", ", so words holding a comma, or reading as one of the options, record the
        // same as some other answer, and the record could not show which was given.
        if (field.Multi && words.Contains(',', StringComparison.Ordinal))
        { return (null, none, null, $"\"{field.Name}\": an answer of your own to a list of several choices cannot hold a comma, which Claude's record could not tell apart; answer at the machine"); }
        if (field.Multi && field.Options.Any(o => InjectableText.Flatten(o) == words))
        { return (null, none, null, $"\"{field.Name}\": that answer of your own reads as one of the options; tick the option instead"); }
        // Shown on a row and read back from it, so every character must be exactly one cell: then the row after typing is as
        // long as the words, and "reads as the words" means what it says. Refused before any key unless that is PROVED, and it
        // is proved by where the character is, never by a table of widths. Twice a width check stood here and twice it let a
        // two-cell word through to the keys, with only the read-back to stop it: first by category, then by Composer.Cells,
        // whose table of wide ranges is partial and took a watch, an umbrella, a hot beverage and the angle brackets U+2329
        // and U+232A for one cell each (#7986 review, P1, at 85ce16bc4 and again at c85306dff). A missed wide character
        // admits; so nothing here depends on having listed them all. Composer.Cells stays as a second check only.
        if (!words.All(OneCell) || AgentReplies.Composer.Cells(words) != words.Length)
        { return (null, none, null, $"\"{field.Name}\": this answer holds characters that cannot be checked on Claude's screen; answer at the machine"); }
        return (field, ticked, words, null);
    }

    // One display cell, for certain: printable ASCII, or a letter, digit, mark of punctuation or symbol in a block that holds
    // no East Asian Wide or Fullwidth character at all (Latin-1 and Latin Extended-A and -B, Greek, Cyrillic and its
    // supplement, the dashes, quotes, bullets and ellipsis of General Punctuation up to U+2027, and the currency signs).
    // Within those, nothing that takes no cell: a combining or enclosing mark, a format character (the soft hyphen), a
    // space other than the plain one, a control or an unassigned code. Everything else is refused whatever its width:
    // other scripts, arrows, dingbats, emoji, fullwidth and halfwidth forms, surrogates, private use.
    // (Some of what is admitted is East Asian "Ambiguous", which a console in an East Asian code page may draw two cells
    // wide. Plan refuses all but printable ASCII there, by the console's code page (#8063).)
    static bool OneCell(char c)
    {
        if (c is >= ' ' and <= '~') { return true; }
        if (c is not ((>= '¡' and <= 'ɏ') or (>= 'Ͱ' and <= 'Ͽ') or (>= 'Ѐ' and <= 'ԯ') or (>= '‐' and <= '‧') or (>= '₠' and <= '₿'))) { return false; }
        return char.GetUnicodeCategory(c) is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter or UnicodeCategory.OtherLetter
            or UnicodeCategory.ModifierLetter or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.OtherNumber or UnicodeCategory.DashPunctuation
            or UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation or UnicodeCategory.OtherPunctuation or UnicodeCategory.OpenPunctuation
            or UnicodeCategory.ClosePunctuation or UnicodeCategory.ConnectorPunctuation or UnicodeCategory.MathSymbol or UnicodeCategory.CurrencySymbol
            or UnicodeCategory.ModifierSymbol or UnicodeCategory.OtherSymbol;
    }

    [GeneratedRegex(@"^(> )?\d+\. ", RegexOptions.CultureInvariant)]
    private static partial Regex Numbered();
}
