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
// The form as the screen shows it, for one question whose answer is a single choice: its rows from the question's text
// to the footer exactly as read (Rows), and which of them is the free-text row and which the footer.
public sealed record ClaudeOtherScreen(IReadOnlyList<ScreenRow> Rows, int OtherRow, int FooterRow, string Marked)
{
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

    // The prompt on screen, or why it cannot be told: the question's own text on one row, each option in order as
    // "n. label" (anything between two of them is that option's description), the selection on the first option
    // where the prompt opens, then "n+1. Type something else", then the footer. Anything else is not this prompt as
    // captured, and nothing is typed into what cannot be recognised.
    public static (ClaudeOtherScreen? Screen, string? Problem) Read(IReadOnlyList<string> rows, ClaudeField field)
    {
        const string unseen = "Claude's question could not be found on its screen as the host knows it; answer at the machine";
        if (field.Multi) { return (null, "a list of several choices takes no answer of your own from here; answer at the machine"); }
        var question = -1;
        for (var i = rows.Count - 1; i >= 0 && question < 0; i--) { if (rows[i].Trim(' ') == field.Name) { question = i; } }
        if (question < 0) { return (null, unseen); }
        var at = question + 1;
        string? marked = null;
        for (var n = 1; n <= field.Options.Count + 1; n++)
        {
            var text = $"{n.ToString(CultureInfo.InvariantCulture)}. {(n <= field.Options.Count ? field.Options[n - 1] : Label)}";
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
                    found = true;
                }
                // A description is words under its option. A row numbered like an option, or the footer, where the
                // next option should be means the list is not the one asked.
                else if (n == 1 ? row.Length != 0 : Numbered().IsMatch(row) || row.Contains("esc to cancel", StringComparison.OrdinalIgnoreCase)) { return (null, unseen); }
            }
            if (!found) { return (null, unseen); }
        }
        var other = at - 1;
        for (; at < rows.Count && rows[at].Trim(' ').Length == 0; at++) { }
        // By words, not by case: 2.1.340 wrote "Enter to select · Esc to cancel", 2.1.341 "enter to select · esc to cancel" (seen live).
        if (at >= rows.Count || !rows[at].Contains("enter to select", StringComparison.OrdinalIgnoreCase) || !rows[at].Contains("esc to cancel", StringComparison.OrdinalIgnoreCase)) { return (null, unseen); }
        return (new([.. Enumerable.Range(question, at - question + 1).Select(i => new ScreenRow(i, rows[i].TrimEnd(' ')))], other, at, marked!), null);
    }

    // The keys for the words, each send held to the screen:
    //   1. Down once per option, only while the prompt still reads exactly as it was read (so the selection is on the
    //      first option and nothing has moved);
    //   2. the words, only once the free-text row is the selected one and the footer offers to submit it;
    //   3. Enter, only once that row reads as the words typed, nothing more and nothing less.
    // A send whose rows do not hold types nothing, and the prompt is left as it was for the person at the machine.
    public static (ClaudePlan? Plan, string? Problem) Plan(ClaudeForm form, AnswerRequest answer, ClaudeOtherScreen screen)
    {
        var (field, words, problem) = Words(form, answer);
        if (field is null || words is null) { return (null, problem); }
        // A console in an East Asian code page may draw an East Asian Ambiguous character two cells wide, and much of what
        // OneCell admits is Ambiguous; there only printable ASCII is one cell for certain. Proved by the code page, never by a
        // table of which characters are Ambiguous (#8063). A code page not known keeps OneCell alone: the read-back, which
        // every send is held to, still stops a wrong submit there, and refusing every accent after a failed read would cost
        // the common case for a rare one.
        if (screen.CodePage is { EastAsian: true } && !words.All(c => c is >= ' ' and <= '~'))
        { return (null, $"\"{field.Name}\": Claude's console is in an East Asian code page, so only plain ASCII can be checked on its screen; answer at the machine"); }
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

    // Whether the answer is words of the person's own for a question asked by itself: what AnswerService sends this
    // way. Anything else (several questions, a list of several choices) goes to ClaudePlanner, which refuses the words.
    public static bool Asked(ClaudeForm form, AnswerRequest answer) =>
        form.Fields is [{ Multi: false } field] && answer.Fields is { } given && given.TryGetValue(field.Name, out var value)
        && value.ValueKind == JsonValueKind.Object && value.TryGetProperty("other", out _);

    // What Claude should record for the words, with no keys: for an answer already typed that is read again later
    // (a resend, a restart), when there is no screen to plan from and nothing more to type.
    public static ClaudePlan? Expected(ClaudeForm form, AnswerRequest answer) =>
        Words(form, answer) is ({ } field, { } words, _) ? new(new KeyPlan([]), [(field.Name, words)]) { SubmitsDirectly = true } : null;

    static (ClaudeField? Field, string? Words, string? Problem) Words(ClaudeForm form, AnswerRequest answer)
    {
        if (form.Fields is not [{ Multi: false } field]) { return (null, null, "an answer of your own can be typed only into a question asked by itself; answer at the machine"); }
        if (answer.Fields is null || !answer.Fields.TryGetValue(field.Name, out var value) || value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("other", out var other) || other.ValueKind != JsonValueKind.String)
        { return (null, null, $"\"{field.Name}\": no answer of your own was given"); }
        var words = InjectableText.Flatten(InjectableText.Collapse(other.GetString()!));
        if (words.Length == 0) { return (null, null, $"\"{field.Name}\": the other answer is empty"); }
        if (words.Length > MaxWords) { return (null, null, $"\"{field.Name}\": an answer of your own longer than {MaxWords} characters cannot be checked on Claude's screen; shorten it, or answer at the machine"); }
        // Shown on a row and read back from it, so every character must be exactly one cell: then the row after typing is as
        // long as the words, and "reads as the words" means what it says. Refused before any key unless that is PROVED, and it
        // is proved by where the character is, never by a table of widths. Twice a width check stood here and twice it let a
        // two-cell word through to the keys, with only the read-back to stop it: first by category, then by Composer.Cells,
        // whose table of wide ranges is partial and took a watch, an umbrella, a hot beverage and the angle brackets U+2329
        // and U+232A for one cell each (#7986 review, P1, at 85ce16bc4 and again at c85306dff). A missed wide character
        // admits; so nothing here depends on having listed them all. Composer.Cells stays as a second check only.
        if (!words.All(OneCell) || AgentReplies.Composer.Cells(words) != words.Length)
        { return (null, null, $"\"{field.Name}\": this answer holds characters that cannot be checked on Claude's screen; answer at the machine"); }
        return (field, words, null);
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
