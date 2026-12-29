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
    const string Next = "Next";
    const string Unseen = "Claude's question could not be found on its screen as the host knows it; answer at the machine";
    const string SubmitPad = "   ";
    const char Ticked = '\u221A';

    // The prompt on screen, or why it cannot be told: the question's own text on one row, each option in order as
    // "n. label" (a list of several choices: "n. [ ] label", none ticked; anything between two of them is that option's
    // description), the selection on the first option where the prompt opens, then "n+1. Type something else" (and, for
    // several choices, "Submit" under it), then the footer. Anything else is not this prompt as captured, and nothing is
    // typed into what cannot be recognised.
    public static (ClaudeOtherScreen? Screen, string? Problem) Read(IReadOnlyList<string> rows, ClaudeField field, bool inForm = false)
    {
        const string unseen = Unseen;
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
            if (at >= rows.Count || rows[at].TrimEnd(' ') != new string(' ', marked!.Length) + SubmitPad + (inForm ? Next : Submit)) { return (null, unseen); }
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
    // A list of several choices (#42) walks its options one row at a time instead (MultiSends).
    public static (ClaudePlan? Plan, string? Problem) Plan(ClaudeForm form, AnswerRequest answer, ClaudeOtherScreen screen)
    {
        var (field, ticked, words, problem) = Words(form, answer);
        if (field is null || words is null) { return (null, problem); }
        // A console in an East Asian code page may draw an East Asian Ambiguous character two cells wide, and much of what
        // OneCell admits is Ambiguous; there only printable ASCII is one cell for certain. Proved by the code page, never by a
        // table of which characters are Ambiguous (#8063). A code page not known keeps OneCell alone: the read-back, which
        // every send is held to, still stops a wrong submit there, and refusing every accent after a failed read would cost
        // the common case for a rare one.
        if (NotOneCell(field, words, screen.CodePage) is { } wide) { return (null, wide); }
        if (field.Multi && screen.SubmitRow < 0) { return (null, Unseen); }
        var sends = field.Multi ? MultiSends(field, ticked, words, screen, Submit) : ChoiceSends(field, words, screen);
        return (Recorded(field, ticked, words, new KeyPlan(sends)), null);
    }

    static string? NotOneCell(ClaudeField field, string? words, ConsoleCodePage? codePage) =>
        codePage is { EastAsian: true } && words is not null && !words.All(c => c is >= ' ' and <= '~')
            ? $"\"{field.Name}\": Claude's console is in an East Asian code page, so only plain ASCII can be checked on its screen; answer at the machine" : null;

    static List<KeySend> ChoiceSends(ClaudeField field, string words, ClaudeOtherScreen screen)
    {
        var row = $"{screen.Marked}{(field.Options.Count + 1).ToString(CultureInfo.InvariantCulture)}. ";
        // Either case of the footer (above). There is no "contains, ignoring case" check, so the two spellings seen are named.
        ScreenRowCheck[] submits = [new(screen.FooterRow, ScreenCheck.WithAny, ["Enter to submit", "enter to submit"]), new(screen.FooterRow, ScreenCheck.WithNoneIgnoreCase, ["enter to select"])];
        // Each send also holds the question's own row, so a same-layout question asked in its place is not answered (#9124 review, Q16).
        return
        [
            new(string.Concat(Enumerable.Repeat(KeyPlan.Down, field.Options.Count)), false, 0, MoveMs, screen.Rows),
            new(words, false, 0, WordsMs, [screen.Rows[0], new(screen.OtherRow, row + Label)], submits),
            new("", true, ClaudePlanner.FieldEnterDelayMs, ClaudePlanner.AfterFieldMs, [screen.Rows[0], new(screen.OtherRow, row + words)], submits),
        ];
    }

    // A list of several choices, as walk C on #42 drove it, each send held to the row it acts on:
    //   1. for each option from the first: Space, if it is to be ticked, only while its row is the selected one and still
    //      unticked; then Down, only while its row is the selected one and ticked or not as the answer has it (the first
    //      send is held instead to the prompt exactly as it was read);
    //   2. the words, only once the free-text row is the selected one, unticked, and the footer offers "enter to confirm";
    //   3. Enter, only once that row reads as ticked and as the words typed, which moves the selection to Submit (2 and 3
    //      are each held to the question's own row too, #9124 review);
    //   4. Enter, only once the commit row (Submit, or Next in a form) is the selected row under it and every option and
    //      the free-text row read ticked or not as the answer has them, the free-text row as the words or unticked (walk C,
    //      C4; walk B): Enter sends whatever is ticked then, so a tick changed at the machine in the gap is never sent (#9102
    //      review, Q16), and to the question's own row, so a same-layout list asked in its place is not answered.
    // With no words (a form's list, walk B), Down from the free-text row while it is selected and unticked, for step 2 and 3.
    // In a form the row under the free-text row is Next, and its Enter goes on to the next question or the review.
    static List<KeySend> MultiSends(ClaudeField field, IReadOnlySet<int> ticked, string? words, ClaudeOtherScreen screen, string commit)
    {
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
        if (words is null) { sends.Add(new(KeyPlan.Down, false, 0, MoveMs, [new(screen.OtherRow, Row(other, true, false, Label))], confirms)); }
        else
        {
            sends.Add(new(words, false, 0, WordsMs, [screen.Rows[0], new(screen.OtherRow, Row(other, true, false, Label))], confirms));
            sends.Add(new("", true, ClaudePlanner.FieldEnterDelayMs, ClaudePlanner.AfterFieldMs, [screen.Rows[0], new(screen.OtherRow, Row(other, true, true, words))], confirms));
        }
        List<ScreenRow> sending = [screen.Rows[0], .. field.Options.Select((label, i) => new ScreenRow(screen.OptionRows[i], Row(i, false, ticked.Contains(i), label)))];
        sending.Add(new(screen.OtherRow, words is null ? Row(other, false, false, Label) : Row(other, false, true, words)));
        sending.Add(new(screen.SubmitRow, screen.Marked + SubmitPad + commit));
        sends.Add(new("", true, ClaudePlanner.FieldEnterDelayMs, ClaudePlanner.AfterFieldMs, sending, confirms));
        return sends;
    }

    // #42 part b: a form of several questions with words of the person's own in any of them. The rows of a question are
    // drawn only once the one before it is committed, so the form is typed a step at a time in one typing turn, each step
    // planned from the screen as read then (AnswerService): Step(0) for the first question, Step(1) for the second, and
    // Step(n) for the review screen that follows the last. What Claude should record, with no keys:
    public static (ClaudePlan? Plan, string? Problem) Form(ClaudeForm form, AnswerRequest answer)
    {
        var fields = new List<(string, string)>();
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        var headers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in form.Fields)
        {
            var (ticked, words, problem) = Part(field, answer);
            if (problem is not null) { return (null, problem); }
            if (string.IsNullOrWhiteSpace(field.Header)) { return (null, $"\"{field.Name}\": Claude's question has no header to read its answer back by; answer at the machine"); }
            if (!headers.Add(field.Header.Trim())) { return (null, $"\"{field.Name}\": two of Claude's questions have the same header, so their answers cannot be told apart; answer at the machine"); }
            var recorded = Recorded(field, ticked, words, new KeyPlan([]));
            // The review shows a list left empty as "Header:  Not answered" (2.1.351 on #42), so an answer reading the same could
            // not be told from one cleared at the machine before the review Enter (#9125 review).
            if (field.Multi && recorded.Fields.Any(f => InjectableText.Flatten(f.Item2) == NotAnswered))
            { return (null, $"\"{field.Name}\": Claude shows a list left empty as \"{NotAnswered}\", so that answer cannot be read back; answer at the machine"); }
            fields.AddRange(recorded.Fields);
            if (recorded.Ambiguous is { } a) { ambiguous.UnionWith(a); }
        }
        return (new(new KeyPlan([]), fields, ambiguous) { SubmitsDirectly = true }, null);
    }

    // A form's step from its screen: a question's keys (Read, with Next under a list's free-text row), or for the step after
    // the last one Enter on the review screen, only while it shows each question's answer as Claude will record it and
    // "Submit answers" selected (walk B, B4b): the review's Enter is the form's own submit, so it is held like the rest.
    const string NotAnswered = "Not answered";

    public static (KeyPlan? Keys, string? Problem) Step(ClaudeForm form, AnswerRequest answer, int step, IReadOnlyList<string> rows, ConsoleCodePage? codePage = null)
    {
        if (step < 0 || step > form.Fields.Count) { return (null, $"Claude's form has no step {step.ToString(CultureInfo.InvariantCulture)}; answer at the machine"); }
        var (plan, refused) = Form(form, answer);
        if (plan is null) { return (null, refused); }
        // A list whose joined answer could read the same for another choice of its options cannot be told apart on the review,
        // so its Enter could submit a selection changed at the machine (#9125 review, P2): such a form is refused before any key.
        if (plan.Ambiguous is { Count: > 0 } ambiguous)
        { return (null, $"\"{ambiguous.Order(StringComparer.Ordinal).First()}\": its choices could read the same joined together on Claude's review; answer at the machine"); }
        // As Plan (#8063), for the words of every question, so a form is refused before any key (#9125 review, P2).
        if (form.Fields.Select(f => NotOneCell(f, Part(f, answer).Words, codePage)).FirstOrDefault(p => p is not null) is { } wide) { return (null, wide); }
        if (step == form.Fields.Count) { return Review(form, plan, rows); }
        var field = form.Fields[step];
        var (screen, problem) = Read(rows, field, inForm: true);
        if (screen is null) { return (null, problem); }
        var (ticked, words, _) = Part(field, answer);
        if (field.Multi) { return (new KeyPlan(MultiSends(field, ticked, words, screen, Next)), null); }
        if (words is not null) { return (new KeyPlan(ChoiceSends(field, words, screen)), null); }
        var index = ticked.Single();
        ScreenRowCheck[] selects = [new(screen.FooterRow, ScreenCheck.WithAny, ["enter to select", "Enter to select"])];
        var sends = new List<KeySend>();
        if (index > 0) { sends.Add(new(string.Concat(Enumerable.Repeat(KeyPlan.Down, index)), false, 0, MoveMs, screen.Rows)); }
        sends.Add(new("", true, ClaudePlanner.FieldEnterDelayMs, ClaudePlanner.AfterFieldMs,
            index > 0 ? [screen.Rows[0], new(screen.OptionRows[index], $"{screen.Marked}{(index + 1).ToString(CultureInfo.InvariantCulture)}. {field.Options[index]}")] : screen.Rows, selects));
        return (new KeyPlan(sends), null);
    }

    static (KeyPlan? Keys, string? Problem) Review(ClaudeForm form, ClaudePlan plan, IReadOnlyList<string> rows)
    {
        const string unseen = "Claude's review of the answers could not be read as typed; finish it at the machine";
        var submit = -1;
        for (var i = rows.Count - 1; i >= 0 && submit < 0; i--) { if (rows[i].Trim(' ') == "> 1. Submit answers") { submit = i; } }
        if (submit < 0 || submit + 1 >= rows.Count || rows[submit + 1].Trim(' ') != "2. Cancel") { return (null, unseen); }
        var footer = submit + 2;
        for (; footer < rows.Count && rows[footer].Trim(' ').Length == 0; footer++) { }
        if (footer >= rows.Count || !rows[footer].Contains("enter to select", StringComparison.OrdinalIgnoreCase)) { return (null, unseen); }
        var held = new List<ScreenRow> { new(submit, rows[submit].TrimEnd(' ')), new(submit + 1, rows[submit + 1].TrimEnd(' ')), new(footer, rows[footer].TrimEnd(' ')) };
        // Each answer on its own row straight above, as "Header:  answer", one row to a question in the form's order.
        var at = submit - 1;
        for (; at >= 0 && rows[at].Trim(' ').Length == 0; at--) { }
        for (var f = form.Fields.Count - 1; f >= 0; f--, at--)
        {
            var prefix = form.Fields[f].Header + ":";
            var shown = at < 0 ? "" : rows[at].Trim(' ');
            if (!shown.StartsWith(prefix, StringComparison.Ordinal) || InjectableText.Flatten(shown[prefix.Length..].Trim(' ')) != InjectableText.Flatten(plan.Fields[f].Answer)) { return (null, unseen); }
            held.Add(new(at, rows[at].TrimEnd(' ')));
        }
        return (new KeyPlan([new("", true, ClaudePlanner.FieldEnterDelayMs, ClaudePlanner.AfterFieldMs, held)]), null);
    }

    // Whether the answer holds words of the person's own: what AnswerService sends this way. A question asked by itself
    // is typed in one plan (Plan); a form of several, a step at a time (Form, Step; #42 part b).
    public static bool Asked(ClaudeForm form, AnswerRequest answer) =>
        answer.Fields is { } given && form.Fields.Any(field => given.TryGetValue(field.Name, out var value)
            && (field.Multi ? value.ValueKind == JsonValueKind.Array && value.EnumerateArray().Any(IsOther) : IsOther(value)));

    // What Claude should record for the words, with no keys: for an answer already typed that is read again later
    // (a resend, a restart), when there is no screen to plan from and nothing more to type.
    public static ClaudePlan? Expected(ClaudeForm form, AnswerRequest answer) => form.Fields.Count > 1 ? Form(form, answer).Plan
        : Words(form, answer) is ({ } field, var ticked, { } words, _) ? Recorded(field, ticked, words, new KeyPlan([])) : null;

    // Claude records a list of several choices as the ticked labels in list order, then the words, joined by ", ".
    static ClaudePlan Recorded(ClaudeField field, IReadOnlySet<int> ticked, string? words, KeyPlan keys) => field.Multi
        ? new(keys, [(field.Name, string.Join(", ", ticked.Order().Select(i => field.Options[i]).Concat(words is null ? [] : [words])))],
            ClaudePlanner.Joinable(field) ? new HashSet<string>(StringComparer.Ordinal) { field.Name } : null) { SubmitsDirectly = true }
        : new(keys, [(field.Name, words ?? field.Options[ticked.Single()])]) { SubmitsDirectly = true };

    static bool IsOther(JsonElement value) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty("other", out _);

    static (ClaudeField? Field, IReadOnlySet<int> Ticked, string? Words, string? Problem) Words(ClaudeForm form, AnswerRequest answer)
    {
        var none = new SortedSet<int>();
        if (form.Fields is not [var field]) { return (null, none, null, "an answer of your own can be typed only into a question asked by itself; answer at the machine"); }
        if (answer.Fields is null || !answer.Fields.ContainsKey(field.Name)) { return (null, none, null, $"\"{field.Name}\": no answer of your own was given"); }
        var (ticked, words, problem) = Part(field, answer);
        if (problem is not null || words is null) { return (null, none, null, problem ?? $"\"{field.Name}\": no answer of your own was given"); }
        return (field, ticked, words, null);
    }

    // One question's answer: the options chosen or ticked, and the words of the person's own if any; or why it cannot be typed.
    static (IReadOnlySet<int> Ticked, string? Words, string? Problem) Part(ClaudeField field, AnswerRequest answer)
    {
        var ticked = new SortedSet<int>();
        if (answer.Fields is null || !answer.Fields.TryGetValue(field.Name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        { return (ticked, null, $"Claude's prompt cannot leave \"{field.Name}\" unanswered; choose a value for it"); }
        JsonElement? given = null;
        if (!field.Multi)
        {
            if (value.ValueKind == JsonValueKind.String)
            {
                var index = field.Options.ToList().IndexOf(value.GetString()!);
                if (index < 0) { return (ticked, null, $"\"{field.Name}\": not one of the choices"); }
                ticked.Add(index);
                return (ticked, null, null);
            }
            given = value;
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                if (IsOther(item))
                {
                    if (given is not null) { return (ticked, null, $"\"{field.Name}\": only one answer of your own can be given"); }
                    given = item;
                    continue;
                }
                var index = item.ValueKind == JsonValueKind.String ? field.Options.ToList().IndexOf(item.GetString()!) : -1;
                if (index < 0) { return (ticked, null, $"\"{field.Name}\": not one of the choices"); }
                ticked.Add(index);
            }
            // A list submitted with nothing ticked records no answer to it at all (walk B), so it is refused.
            if (given is null) { return ticked.Count > 0 ? (ticked, null, null) : (ticked, null, $"\"{field.Name}\": choose at least one option"); }
        }
        if (given is not { ValueKind: JsonValueKind.Object } asked || !asked.TryGetProperty("other", out var other) || other.ValueKind != JsonValueKind.String)
        { return (ticked, null, $"\"{field.Name}\": no answer of your own was given"); }
        var words = InjectableText.Flatten(InjectableText.Collapse(other.GetString()!));
        if (words.Length == 0) { return (ticked, null, $"\"{field.Name}\": the other answer is empty"); }
        if (words.Length > MaxWords) { return (ticked, null, $"\"{field.Name}\": an answer of your own longer than {MaxWords} characters cannot be checked on Claude's screen; shorten it, or answer at the machine"); }
        // Claude joins a list's answers with ", ", so words holding a comma, or reading as one of the options, record the
        // same as some other answer, and the record could not show which was given.
        if (field.Multi && words.Contains(',', StringComparison.Ordinal))
        { return (ticked, null, $"\"{field.Name}\": an answer of your own to a list of several choices cannot hold a comma, which Claude's record could not tell apart; answer at the machine"); }
        if (field.Multi && field.Options.Any(o => InjectableText.Flatten(o) == words))
        { return (ticked, null, $"\"{field.Name}\": that answer of your own reads as one of the options; tick the option instead"); }
        // Shown on a row and read back from it, so every character must be exactly one cell: then the row after typing is as
        // long as the words, and "reads as the words" means what it says. Refused before any key unless that is PROVED, and it
        // is proved by where the character is, never by a table of widths. Twice a width check stood here and twice it let a
        // two-cell word through to the keys, with only the read-back to stop it: first by category, then by Composer.Cells,
        // whose table of wide ranges is partial and took a watch, an umbrella, a hot beverage and the angle brackets U+2329
        // and U+232A for one cell each (#7986 review, P1, at 85ce16bc4 and again at c85306dff). A missed wide character
        // admits; so nothing here depends on having listed them all. Composer.Cells stays as a second check only.
        if (!words.All(OneCell) || AgentReplies.Composer.Cells(words) != words.Length)
        { return (ticked, null, $"\"{field.Name}\": this answer holds characters that cannot be checked on Claude's screen; answer at the machine"); }
        return (ticked, words, null);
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
