using System.Globalization;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery.AgentReplies;

// The input box of a Claude Code or Codex session as its screen shows it: the rows it spans,
// what is typed in it, and whether that is nothing. Without agent-ha-bridge's hooks the host
// cannot see a permission prompt, an AskUserQuestion or a Codex approval waiting, and a reply
// typed into one would answer it: words pick an option, and Enter accepts the highlighted one.
// Each of those takes the input box's place on screen, so a reply is typed only while the
// input box is positively on screen, and only while its rows still read as they did a moment
// before (KeySend.Expect). Labeled marks a Claude box found under a top rule that carries a
// label: it is typed into only while Empty.
public sealed record Composer(IReadOnlyList<ScreenRow> Rows, string Content, bool Empty, bool Labeled = false)
{
    public IReadOnlyList<ScreenRowCheck>? Checks { get; init; }
    // The cursor cell that proved a Claude box empty (ClaudeComposer.Find); its keys are held to it.
    public ScreenCell? Caret { get; init; }
    internal Composer ForHandoff(AgentKind agent, IReadOnlyList<string> rows, bool requireIdle)
    {
        var start = Rows[0].Row + (agent == AgentKind.Claude ? 1 : 0);
        var end = agent == AgentKind.Claude ? Rows[^1].Row - 1 : Empty ? Rows[^1].Row - 3 : Rows[^1].Row;
        var signs = agent == AgentKind.Claude ? ClaudeComposer.Dialog : CodexComposer.Dialog;
        if (requireIdle) { signs = [.. signs, "esc to interrupt", "esc to stop", "ctrl+c to interrupt"]; }
        var checks = Enumerable.Range(Rows[0].Row, rows.Count - Rows[0].Row).Where(r => r < start || r > end)
            .Select(r => new ScreenRowCheck(r, ScreenCheck.WithNoneIgnoreCase, signs)).ToList();
        if (agent == AgentKind.Codex && Empty) { checks.Add(new(Rows.First(r => r.Text.Contains("? for shortcuts", StringComparison.Ordinal)).Row, ScreenCheck.WithAny, ["? for shortcuts"])); }
        var last = rows.Count - 1;
        while (last >= 0 && rows[last].Trim().Length == 0) { last--; }
        // #5301 review F1: a fixed-height window has nothing below its last row, so a Codex box
        // with words in it is pinned to its status row and the blank padding under its footer:
        // a paragraph drawn in above the status pushes it down and stops Enter.
        if (agent == AgentKind.Codex && !Empty && last >= 1) { checks.Add(new(last - 1, ScreenCheck.WithAny, [" · "])); }
        checks.Add(new(agent == AgentKind.Codex && !Empty ? last + 1 : rows.Count, ScreenCheck.BlankFrom, []));
        if (Caret is { } caret) { checks.Add(ScreenRowCheck.Cursor(caret)); }
        return this with { Rows = agent == AgentKind.Claude ? Rows : ClaudeComposer.Span(rows, start, Math.Min(end + 1, rows.Count - 1)), Checks = checks };
    }

    // What a Claude or Codex handoff may type and still read back (#6158): readback holds the box's first row, so the words fit
    // above Claude's bottom rule and footer, or Codex's blank, status and footer rows; sized short like Copilot's Fit.
    internal Func<string, bool>? Fit(AgentKind agent, IReadOnlyList<string> rows)
    {
        var last = rows.Count - 1;
        while (last > Rows[^1].Row && rows[last].Trim().Length == 0) { last--; }
        var (columns, lines) = agent == AgentKind.Claude
            ? (Rows[^1].Text.TrimEnd().Length - 4, rows.Count - (last - Rows[^1].Row) - Rows[0].Row - 2)
            : (rows.Max(r => r.TrimEnd().Length) - 3, rows.Count - Rows[0].Row - 3);
        return columns <= 0 || lines <= 0 ? null
            : text => text.Split('\n').Sum(line => Copilot.CopilotInputBoxReader.Wrapped(line + " ", columns)) <= lines;
    }

    // Whether the box holds exactly these words. Whitespace is ignored altogether: the box
    // wraps a long line wherever it likes, even inside a hyphenated word.
    public bool Holds(string words) => Dense(words).Length > 0 && string.Equals(Dense(Content), Dense(words), StringComparison.Ordinal);

    // Whether the box holds the start of these words and no more: an agent busy drawing its own
    // output takes typed keys in slowly, and shows them as it does.
    public bool Begins(string words) => Dense(Content) is { Length: > 0 } dense && dense.Length < Dense(words).Length
        && Dense(words).StartsWith(dense, StringComparison.Ordinal);

    // Code 2.1.334: two-cell gutter, rule-width-minus-four input; only proven display-cell wraps may drop one ASCII space.
    internal bool HoldsExactly(AgentKind agent, string words) => Consumed(agent, words) is var at and > 0
        && (agent == AgentKind.Claude ? words.AsSpan(at).Trim(' ').IsEmpty : words.AsSpan(at).IsWhiteSpace());

    // #8527: whether the box shows, character for character, the start of the first `typed` characters of these words (the
    // most the sends so far put there), under the same wrap rules as HoldsExactly; a box whose spacing differs does not.
    // #8840: rows are read with their padding trimmed, so a space typed after the words reads as none. For Claude only the
    // console's cursor proves where the box ends: just past the last row's words, plus at most the spaces the host typed next.
    // #8962 review: that is the caret, not the input's end (a person's space stepped back over hides past it), so a withdrawal
    // erases only up to the caret and checks the input's end before crediting the box as empty.
    // #10593 review (Q40): Codex's row is read trimmed too, so its caret must also sit where the written words end.
    internal bool BeginsExactly(AgentKind agent, string words, int typed, ScreenCell? cursor)
    {
        var mine = words[..Math.Clamp(typed, 0, words.Length)];
        if (Consumed(agent, mine, takeback: true) is not (var at and > 0)) { return false; }
        var last = agent == AgentKind.Claude ? Rows[^2] : Rows[0];
        var drawn = Cells(last.Text[Math.Min(2, last.Text.Length)..]);
        var spaces = mine.Length - at - mine.AsSpan(at).TrimStart(' ').Length;
        return drawn >= 0 && cursor is { } c && c.Row == last.Row && c.Column >= 2 + drawn && c.Column <= 2 + drawn + spaces;
    }

    // How many characters of `words` the box's rows read back as, from the start; -1 when any row does not.
    int Consumed(AgentKind agent, string words, bool takeback = false)
    {
        var at = 0;
        var previous = "";
        foreach (var (row, i) in (agent == AgentKind.Claude ? Rows.Skip(1).SkipLast(1) : Rows).Select((r, i) => (r.Text, i)))
        {
            if (agent == AgentKind.Claude && (row.Length < 2 || (i == 0 ? row[1] is not (' ' or '\u00A0') : !row.StartsWith("  ", StringComparison.Ordinal)))) { return -1; }
            // #8808: Codex's rows carry no width to prove a wrap by, and a person's Enter looks the same; a takeback refuses any
            // second row, and a handoff's readback steps over only ASCII spaces and newlines at one.
            if (i > 0 && agent == AgentKind.Codex && takeback) { return -1; }
            var line = agent == AgentKind.Codex && i > 0 ? row.Trim(' ') : row[Math.Min(2, row.Length)..].TrimEnd(' ');
            if (i > 0 && agent == AgentKind.Codex) { while (at < words.Length && words[at] is ' ' or '\n') { at++; } }
            else if (i > 0)
            {
                // #8504: Code wraps with wrap-ansi's trim:false; spaces fill a row, and only the overflow of a full row opens
                // the next, drawn. Read the row above out to full width (its trailing spaces are not told from padding),
                // then this row's leading spaces as typed.
                if (line.StartsWith(' '))
                {
                    var pad = Rows[^1].Text.Length - 4 - Cells(previous);
                    if (pad < 0 || Cells(previous) < 0 || Cells(words) < 0 || at + pad > words.Length || !words.AsSpan(at, pad).Trim(' ').IsEmpty) { return -1; }
                    at += pad;
                    if (!words.AsSpan(at).StartsWith(line, StringComparison.Ordinal)) { return -1; }
                    at += line.Length;
                    previous = line;
                    continue;
                }
                var rest = words[at..];
                var gap = rest.StartsWith(' ') ? 1 : 0;
                // Past a space, the whole next word must not have fit; cut without one, its next character.
                var next = Cells(gap == 1 ? rest[1..].Split(' ')[0] : rest.Length > 0 ? StringInfo.GetNextTextElement(rest) : "");
                var (columns, used) = (Rows[^1].Text.Length - 4, Cells(previous));
                if (columns <= 0 || used < 0 || next < 0 || used > columns || used + gap + next <= columns || Cells(words) < 0) { return -1; }
                at += gap;
            }
            if (!words.AsSpan(at).StartsWith(line, StringComparison.Ordinal)) { return -1; }
            at += line.Length;
            previous = line;
        }
        return at;
    }

    // -1 unless every character is its own assigned cluster of known width. A lone surrogate reads as U+FFFD.
    internal static int Cells(string text) => StringInfo.ParseCombiningCharacters(text).Length == text.EnumerateRunes().Count() && !text.EnumerateRunes().Any(r => r.Value == 0xFFFD
        || CharUnicodeInfo.GetUnicodeCategory(r.Value) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.NonSpacingMark or UnicodeCategory.OtherNotAssigned
            or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark) ? text.EnumerateRunes().Sum(r => Wide(r.Value) ? 2 : 1) : -1;
    // Only ranges wholly East Asian Wide or Fullwidth in Unicode 15 (U+3248-324F are ambiguous): one missed counts one, which refuses, never admits.
    static bool Wide(int c) => c is >= 0x1100 and <= 0x115F or 0x2705 or 0x274C or >= 0x2E80 and <= 0x303E or >= 0x3041 and <= 0x3247 or >= 0x3250 and <= 0x4DBF
        or >= 0x4E00 and <= 0xA4CF or >= 0xAC00 and <= 0xD7A3 or >= 0xF900 and <= 0xFAFF or >= 0xFE30 and <= 0xFE4F or >= 0xFF01 and <= 0xFF60 or >= 0xFFE0 and <= 0xFFE6 or >= 0x1F300 and <= 0x1F320
        or >= 0x1F400 and <= 0x1F43E or >= 0x1F442 and <= 0x1F4FC or >= 0x1F500 and <= 0x1F53D or >= 0x1F600 and <= 0x1F64F or >= 0x1F680 and <= 0x1F6C5 or >= 0x1F947 and <= 0x1F9FF or >= 0x20000 and <= 0x3FFFD;

    static string Dense(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
}

// Claude Code 2.1: the input row starts with '>' at the left edge, between two full-width
// rules, with the mode line beneath:
//
//   ────────────────
//   > words
//   ────────────────
//     ⏵⏵ auto mode on (shift+tab to cycle)
//
// A permission prompt shows a rule over its own text and indented options (" > 1. Yes") with
// no rule closing them; an AskUserQuestion puts its tabs, not an input row, between its rules,
// and "Esc to cancel" beneath. Neither is an input box (seen live with 2.1.312).
//
// The top rule alone may carry a label, taken to be the session's name (#4791: a hypothesis from
// a person's screenshots; no such screen has been captured):
//
//   ─────── fix the login bug ─
public static class ClaudeComposer
{
    const int MaxInputRows = 12;
    // A label is whatever a session, an agent or a hook named the session, so it is held short.
    const int MinLead = 7;
    const int MaxLabel = 60;
    // Shown in an empty box while replies wait in Claude's queue.
    const string QueuedHint = "Press up to edit queued messages";
    internal static readonly string[] Dialog = ["Esc to cancel", "Enter to select", "Enter to confirm"];

    // `anyWords` reads a dialog phrase inside the box as typed words whatever they are, so a box is found only to be shown
    // not to hold someone's words; it never proves a box safe to type or press into.
    public static Composer? Find(IReadOnlyList<string> rows, int? maxInputRows = null, string? reserved = null, ScreenCell? cursor = null, bool anyWords = false)
    {
        var bottom = rows.Count - 1;
        while (bottom >= 0 && !IsRule(rows[bottom])) { bottom--; }
        if (bottom < 2) { return null; }
        var top = bottom - 1;
        while (top >= 0 && bottom - top <= (maxInputRows ?? MaxInputRows) && !IsRule(rows[top]) && !IsLabeledRule(rows[top])) { top--; }
        if (top < 0 || !(IsRule(rows[top]) || IsLabeledRule(rows[top])) || bottom - top < 2) { return null; }
        var labeled = !IsRule(rows[top]);
        // A labeled line further down could be the real box's bottom, leaving this one text above it.
        if (labeled && rows.Skip(bottom + 1).Any(IsLabeledRule)) { return null; }
        var first = rows[top + 1];
        if (!(first.StartsWith('>') || first.StartsWith('❯'))) { return null; }
        var content = string.Join(' ', Enumerable.Range(top + 1, bottom - top - 1).Select(r => r == top + 1 ? rows[r][1..] : rows[r])).Trim();
        var box = new Composer(Span(rows, top, bottom), content, content.Length == 0 || content == QueuedHint, labeled);
        // #8003: the caret is the console's cursor. Anywhere in the box but its first cell, something is typed, even a lone space
        // the trim hides. On the first cell of a one-row box, the box is empty only when what it shows is proven to be Claude's
        // own hint: a person's draft with the caret moved Home looks the same, and is never typed into (#8328 review).
        if (cursor is { } at && at.Row > top && at.Row < bottom)
        {
            box = at != new ScreenCell(2, top + 1) || bottom - top != 2 ? box with { Empty = false }
                : content.Length == 0 || content == QueuedHint || IsPlaceholder(content) ? box with { Content = "", Empty = true, Caret = at }
                : box;
        }
        var proven = anyWords || (reserved is not null && box.Holds(reserved));
        for (var r = top; r < rows.Count; r++)
        {
            if (proven && r > top && r < bottom) { continue; }
            if (Dialog.Any(d => rows[r].Contains(d, StringComparison.OrdinalIgnoreCase))) { return null; }
        }
        return box;
    }

    // Claude's empty-box placeholder, exactly: Try "<an example prompt>" (Fable's measurements, Claude Code 2.1.340).
    static bool IsPlaceholder(string content) =>
        content.Length > 6 && content.StartsWith("Try \"", StringComparison.Ordinal) && content[^1] == '"' && content.IndexOf('"', 5) == content.Length - 1;

    static bool IsRule(string row)
    {
        var t = row.Trim();
        return t.Length >= 10 && t.All(c => c == '─');
    }

    // Exactly: at the left edge, seven or more line characters, one space, the label, one space,
    // line characters to the end. The label holds no box or block character and no control one.
    static bool IsLabeledRule(string row)
    {
        var t = row.TrimEnd(' ');
        var lead = t.Length - t.TrimStart('─').Length;
        var tail = t.Length - t.TrimEnd('─').Length;
        if (lead < MinLead || t.Length - lead - tail < 3 || t[lead] != ' ' || t[^(tail + 1)] != ' ') { return false; }
        var label = t[(lead + 1)..^(tail + 1)];
        return label.Length <= MaxLabel && !char.IsWhiteSpace(label[0]) && !char.IsWhiteSpace(label[^1])
            && !label.Any(c => c is >= '\u2500' and <= '\u259F' || char.IsControl(c));
    }

    // The rows a reply is held to, Claude's and Codex's, as the injector worker reads them: only
    // the window's padding, ASCII spaces, trimmed. Claude Code draws its prompt as the pointer and
    // a no-break space (`[pointer,"\xA0"]`); trimmed with every white space, it was held as ">"
    // while the worker read ">\u00A0", and every Claude reply was refused (#843 review).
    internal static List<ScreenRow> Span(IReadOnlyList<string> rows, int from, int to) =>
        [.. Enumerable.Range(from, to - from + 1).Select(r => new ScreenRow(r, rows[r].TrimEnd(' ')))];
}

// Codex 0.165: the input row starts with '›' (U+203A) at the left edge, any wrapped lines
// follow it, then a blank row, the status line and the footer. An empty box shows one of
// several placeholders ("Ask Codex to do anything"), so whether it is empty is read from the
// footer instead: "? for shortcuts" is taken to show only while nothing is typed, idle or working
// (not probed live; WithdrawAsync also requires the placeholder before it credits an empty box).
//
//   › Ask Codex to do anything
//
//     GPT-6.1-Sol default · ~\project · title
//     ? for shortcuts
//
// An approval takes the box's place with options, the first of which also starts with '›'
// ("› 1. Yes, proceed (y)"), above "Press enter to confirm or esc to cancel".
public static class CodexComposer
{
    const int MaxRowsBelow = 16;
    internal static readonly string[] Dialog = ["Press enter to confirm", "esc to cancel", "Would you like to", "enter to submit"];

    public static Composer? Find(IReadOnlyList<string> rows, int? maxRowsBelow = null, string? reserved = null)
    {
        var last = rows.Count - 1;
        while (last >= 0 && rows[last].Trim().Length == 0) { last--; }
        var top = last;
        while (top >= 0 && !rows[top].StartsWith('›')) { top--; }
        if (top < 0 || last - top > (maxRowsBelow ?? MaxRowsBelow)) { return null; }
        var end = reserved is null ? top : last - 3;
        if (reserved is not null && (end < top || rows[end + 1].Trim().Length != 0 || !rows[last - 1].Contains(" · ", StringComparison.Ordinal)
            || Enumerable.Range(top, end - top + 1).Any(r => rows[r].Trim().Length == 0))) { return null; }
        while (reserved is null && end < last && rows[end + 1].Trim().Length > 0) { end++; }
        var content = string.Join(' ', Enumerable.Range(top, end - top + 1).Select(r => r == top ? rows[r][1..] : rows[r])).Trim();
        var empty = Enumerable.Range(end + 1, last - end).Any(r => rows[r].Contains("? for shortcuts", StringComparison.Ordinal));
        // An empty box is held to every row down to its footer; one with words in it, to its own.
        var box = new Composer(ClaudeComposer.Span(rows, top, empty ? last : end), content, empty);
        var proven = reserved is not null && box.Holds(reserved);
        for (var r = top; r <= last; r++)
        {
            if (proven && r <= end) { continue; }
            if (Dialog.Any(d => rows[r].Contains(d, StringComparison.OrdinalIgnoreCase))) { return null; }
        }
        return box;
    }
}
