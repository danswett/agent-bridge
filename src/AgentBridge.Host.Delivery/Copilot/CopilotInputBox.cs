namespace AgentBridge.Host.Delivery.Copilot;

// Copilot CLI's input box as its screen shows it, read before a reply is typed into it (#825).
// A reply is typed only into the box, empty, outside shell mode: words already in it would go
// with the reply, and in shell mode Enter runs what the box holds as a shell command.
//
// From Copilot CLI 1.0.105's cli-main.js (minified names; recheck them on a CLI update):
//   * The box is the InputArea (`SUn`), drawn by `qc`. With the prompt frame on (`S$t`: the
//     default outside Apple's Terminal, and what the owner's sessions draw, seen live), it is
//     the "rail" variant: a column of '╻', '┃' per line and '╹' at the left, beside a box with
//     a '▄' top and a '▀' bottom border, the text one column in. The prompt glyph is not drawn
//     there; the mode is only in colour, in the footer's label ("Shell · …", `vEe`/`Jlt`) and,
//     in an empty box, the placeholder "Execute shell command" (`W`).
//   * With the frame off (COPILOT_PROMPT_FRAME=0, Apple's Terminal, or a theme without
//     backgrounds) it is a row between two '─' rules, led by the prompt glyph:
//     `F === "shell" ? "! " : "\u276F "`.
//   * Typing '!' at the start enters shell mode and the '!' is taken out of the text (`onEdit`),
//     so the box's text never shows it.
//   * The footer is the row right under the input area (`oDo`), its parts between '·': the
//     sidebar hint ("← open sidebar") and "/ commands · ? help" (`rDo`) only while the box is
//     empty, the mode label ("Interactive · Allow All", "Shell · …"), "esc exit shell mode"
//     while empty in shell mode, "@ files · # issues" while it holds text, and first, in vim
//     mode, "-- NORMAL --" or "-- INSERT --" (`Zlt`/`XDn`). In vim's normal mode typed keys are
//     commands, and a paste is swallowed.
public sealed record CopilotInputBox(IReadOnlyList<ScreenRow> Rows, string Content)
{
    public bool Empty => Content.Length == 0;
    public int ViewportHeight { get; init; }
    // What an empty box drew under the idle footer: the CLI's own hint, which typed words must replace before an Enter.
    public string Hint { get; init; } = "";
}

// What the screen shows of the one input box it holds, whatever is in it, for a caller that
// acts on what a person left there (#804's Clear and send). Read only; it decides nothing, and
// the reader's refusals do not depend on it.
//   * Rows: the box's rows as read, its edges included.
//   * Content: all of its text, as drawn, its lines joined by '\n'. In shell mode an empty box
//     draws its placeholder, which reads as "Execute shell command".
//   * Lines: how many text rows the box draws between its edges.
//   * Shell: in shell mode, by the plain box's glyph, the placeholder, or the footer's label.
//   * Main: the prompt's own box, at the bottom of the screen directly over its footer (or a
//     turn's row) with nothing but blank rows below.
//   * Complete: its top edge is on screen, so Content is all of it. Only a rail box can be
//     seen cut off (its '┃' rows running from the top of the window); the plain box's lines
//     with its first rule and glyph row scrolled away cannot be told from output, and are not
//     a box at all. Text over the CLI's line cap scrolls inside a box still drawn whole, so a
//     handoff is kept under it (Fit, #6110).
//   * Vim: the vim mode the main box's footer shows ("-- INSERT --", "-- NORMAL --"); None
//     when it shows neither, or the box is not the main one. A running turn's row in a window
//     under 80 columns leaves the label out, so it reads None there too.
//   * BackgroundWait: the anchored footer's explicit wait label and stop-agents control, not an interrupt hint.
public sealed record CopilotInputBoxState(IReadOnlyList<ScreenRow> Rows, string Content, int Lines, bool Shell, bool Main, bool Complete, CopilotVimMode Vim, bool Working = false, bool BackgroundWait = false, bool BackgroundOnly = false);

public enum CopilotVimMode { None, Insert, Normal }

public static partial class CopilotInputBoxReader
{
    const char RailTop = '\u257B';
    const char Rail = '\u2503';
    const char RailBottom = '\u2579';
    const char Rule = '\u2500';
    const string Glyph = "\u276F";
    const string ShellGlyph = "!";
    // What the box shows, empty, in shell mode (`W`).
    const string ShellPlaceholder = "Execute shell command";
    // How much of what is in the box a refusal shows.
    public const int ShownLength = 500;

    // The box, empty and outside shell mode, or why a reply cannot be typed into it; Seen when
    // the screen showed the prompt's box and the problem is what is in it.
    //
    // The box is the one at the bottom of the screen, its bottom edge directly over the footer
    // and nothing but blank rows below that: the CLI draws everything else (the agent's output
    // included) above its input area. Code in that output is drawn as plain text, so rows that
    // look like a box, and a footer under them, can be printed by the agent (Trust's #843
    // review); one drawn above the real box, or above a dialog in its place, is not anchored
    // there. Rail and plain boxes are looked for together, and the screen must show exactly
    // one, so a forged rail cannot hide the real plain box under it.
    //
    // State is what the screen shows of the box, whenever it shows exactly one, refused or not
    // (CopilotInputBoxState).
    public static (CopilotInputBox? Box, string? Problem, bool Seen, CopilotInputBoxState? State) Read(IReadOnlyList<string> rows)
    {
        const string NotFound = "the host could not find Copilot's input box on the session's screen, so it may be asking something there; answer it at the machine, or reply at the machine";
        var found = Rails(rows).Concat(Plain(rows)).ToList();
        // Exactly one whole box; one cut off at the top counts only where there is no other, so
        // it is described but never changes what is refused.
        var whole = found.Where(b => b.Complete).ToList();
        if (whole.Count != 1 && !(whole.Count == 0 && found.Count == 1)) { return (null, NotFound, false, null); }
        if (whole.Count == 1) { found = whole; }
        var (box, glyph, below, complete) = found[0];
        var working = below < rows.Count && Working(rows[below]);
        var main = below < rows.Count && (working || IsFooter(rows[below])) && !rows.Skip(below + 1).Any(r => r.Trim(' ').Length > 0);
        var shell = glyph == ShellGlyph || box.Content == ShellPlaceholder || (main && Shell(rows[below]));
        var vim = !main ? CopilotVimMode.None : Has(rows[below], VimNormal) ? CopilotVimMode.Normal : Has(rows[below], VimInsert) ? CopilotVimMode.Insert : CopilotVimMode.None;
        var state = new CopilotInputBoxState(box.Rows, box.Content, box.Rows.Count - (complete ? 2 : 1), shell, main, complete, vim, working,
            main && working && BackgroundWaitChecks(below, !box.Empty).All(check => check.Passes(rows)),
            main && working && BackgroundOnlyChecks(below, !box.Empty).All(check => check.Passes(rows)));
        // A box cut off at the top was never one the host could find.
        if (!complete) { return (null, NotFound, false, state); }
        if (!main)
        {
            return (null, "Couldn't check Copilot's input box at the machine, so nothing was typed; reply at the machine", false, state);
        }
        var footer = rows[below];
        if (Has(footer, VimNormal))
        {
            return (null, "Copilot's input box at the machine is in vim normal mode, where typed keys act as commands; go back to insert mode there first, or reply at the machine", true, state);
        }
        if (shell)
        {
            return (null, "Copilot's input box at the machine is in shell mode, where a reply would run as a shell command; leave shell mode there (Esc) first, or reply at the machine", true, state);
        }
        // An idle footer lists the commands only while the box is empty (`rDo`; 1.0.128 draws "@ files" for words or a single space,
        // seen live), so text drawn under it is the CLI's own hint, not words (an idle 1.0.127 box read 72 minutes as a draft, Dec 16).
        // The keys still hold the box's rows as drawn, and an Enter after them needs the hint's words gone (HintGone).
        var hint = !box.Empty && !working && Has(footer, "/ commands");
        if (!box.Empty && !hint)
        {
            return (null, AgentBridge.Protocol.ReplyReasons.Draft(box.Content, Shown(box.Content)), true, state);
        }
        // In a window under 80 columns (`LMe`: V5.compact) a running turn's row leaves out the vim
        // and mode labels, and a box holding only spaces in shell mode draws as empty, so an
        // empty box there says nothing of its mode (Trust's #843 review). The width is the box's
        // own bottom edge, which spans the frame.
        if (working && Narrow(box))
        {
            return (null, "Copilot's window at the machine is too narrow to check its input box; reply once the turn ends, or widen it", false, state);
        }
        // An idle footer lists the commands while the box is empty (`rDo`), and only then, so it
        // must; a turn's own row never does, so there the box's own rows, read empty, decide.
        if (glyph is not (null or Glyph) || (!working && !Has(footer, "/ commands")))
        {
            return (null, "Couldn't check Copilot's input box at the machine, so nothing was typed; reply at the machine", false, state);
        }
        return (box with { Content = hint ? "" : box.Content, Hint = hint ? box.Content : "", ViewportHeight = rows.Count }, null, true, state);
    }

    // What is in the box, as a person is shown it: hidden characters escaped (ShownText.Reveal),
    // and no more than ShownLength characters of it.
    public static string Shown(string content)
    {
        var cut = content.Length <= ShownLength ? content : content[..(char.IsHighSurrogate(content[ShownLength - 1]) ? ShownLength - 1 : ShownLength)] + "\u2026";
        return AgentBridge.Protocol.ShownText.Reveal(cut, rightToLeft: true);
    }

    // The footer's word for shell mode: its label ("Shell · Allow All", or "shell" alone) or its
    // hint ("esc exit shell mode").
    static bool Shell(string row) => Parts(row).Any(part => part is "Shell" or "shell" or "esc exit shell mode");

    // The footer's parts, between its '·' separators (`oDo`, `Ft`, `Zlt`, `Xlt`). The model or
    // agent shown at the row's right end (`LMe`) is set apart by spaces only, so a run of two or
    // more spaces divides parts too.
    static List<string> Parts(string row) => ScreenParts.Of(row);

    // The footer parts that say a reply must not be typed into the box: vim's normal mode, and
    // shell mode's label (idle, or in a running turn's row) and hint. Held in the worker, with
    // the box's own rows, up to each key (ScreenRowWithout): the box's rows read the same in
    // those modes, and only the footer tells them apart (#843 review).
    public static readonly IReadOnlyList<string> UnsafeFooter = [VimNormal, "Shell", "shell", "esc exit shell mode"];

    // Something only Copilot's footer under the box, idle or a running turn's row, says: one of
    // these must still be there up to each key, or the footer has gone (a dialog, a resize)
    // and nothing says the box's mode (#843 review).
    public static readonly IReadOnlyList<string> FooterSigns =
    [
        "open sidebar", "/ commands", "? help", "@ files", "# issues", "esc exit shell mode", VimNormal, VimInsert,
        "Interactive", "interactive", "Shell", "shell", "Plan", "plan", "Autopilot", "autopilot",
        "esc interrupt", "esc stop agents", "esc edit prompt", "esc again to", "ctrl+c interrupt", "ctrl+c stop agents", "ctrl+c clear input", " enqueue",
    ];

    // A running turn's own hints (`LMe`), as TurnHints reads them. Under 80 columns that row
    // leaves out the vim and mode labels, so a turn that starts after the box was read would
    // hide them from the footer checks: in a narrow window both of a reply's sends refuse it
    // (Trust's #843 re-review).
    public static readonly IReadOnlyList<string> TurnSigns = ["esc interrupt", "esc stop agents", "esc edit prompt", "esc again to", "ctrl+c interrupt", "ctrl+c stop agents", "ctrl+c clear input", " enqueue"];

    // A turn's intent may say "waiting" while it generates. Require the CLI's stop-agents control too.
    public static ScreenRowCheck[] BackgroundWaitChecks(int footer, bool held = false) =>
    [
        new(footer, ScreenCheck.WithAny, ["Waiting for background agents", "Waiting for background commands"]),
        .. BackgroundOnlyChecks(footer, held),
    ];

    // With text in the box (held), CLI 1.0.114-1.0.121 draws the same control as "ctrl+c clear input", with the enqueue
    // hint while it is processing (#4791). Either form is only drawn when no turn runs: an active turn's "interrupt" wins.
    public static ScreenRowCheck[] BackgroundOnlyChecks(int footer, bool held = false) =>
    [
        new(footer, ScreenCheck.WithAny, held ? ["esc stop agents", "ctrl+c stop agents", "ctrl+c clear input"] : ["esc stop agents", "ctrl+c stop agents"]),
        new(footer, ScreenCheck.WithNone, held ? ["interrupt", "esc edit prompt", "esc again to"] : ["interrupt", "esc edit prompt", "esc again to", " enqueue"]),
    ];

    // Whether the window is under 80 columns (`V5.compact`), measured by the box's own bottom
    // edge, which spans the frame.
    public static bool Narrow(CopilotInputBox box) => box.Rows[^1].Text.TrimEnd().Length < CompactWidth;

    // Before an Enter into a box read empty under its hint: the rows that drew the hint no longer hold its words, so a box the
    // footer misread with words in it sends nothing. A reply holding the hint's words is refused too, never sent with them.
    public static ScreenRowCheck[] HintGone(CopilotInputBox box) => box.Hint.Length == 0 ? [] :
        [.. box.Rows.Skip(1).SkipLast(1).Select(r => new ScreenRowCheck(r.Row, ScreenCheck.WithNone, [.. box.Hint.Split('\n').Select(l => l.Trim(' ')).Where(l => l.Length > 0)]))];

    // What a handoff may type and still read back (#6110): Copilot CLI 1.0.122 shows at most max(3, (height - 4) / 2) input
    // lines (`Ne`) and scrolls the rest out of a box still drawn whole, each line wrapped after its last space that fits, with
    // a cell kept for the cursor (`DUe`). Sized short: a narrower row, two cells for anything not ASCII, a word moved whole.
    // Null when the box's size cannot be read.
    public static Func<string, bool>? Fit(CopilotInputBox box)
    {
        // CLI 1.0.127's plain box (no '╻' top edge) cuts one cell short of the framed width, seen live.
        var framed = box.Rows[0].Text.TrimStart(' ').StartsWith('\u257B');
        var (columns, height) = (box.Rows[^1].Text.TrimEnd().Length - (framed ? 4 : 5), box.ViewportHeight);
        // Never more lines than the window can show between the box's two edges and its footer (#6110).
        var lines = Math.Min(Math.Max(3, (height - 4) / 2), height - 3);
        return columns <= 0 || lines <= 0 ? null : text => text.Split('\n').Sum(line => Wrapped(line + " ", columns)) <= lines;
    }

    internal static int Wrapped(string line, int columns)
    {
        int rows = 1, used = 0, word = 0;
        foreach (var c in line)
        {
            var cells = c < 0x80 ? 1 : 2;
            // A space that does not fit is the break itself: the next row starts empty.
            if (used + cells > columns && c == ' ') { rows++; used = word = 0; continue; }
            if (used + cells > columns) { rows++; used = word < used && word + cells <= columns ? word : 0; }
            used += cells;
            word = c == ' ' ? 0 : word + cells;
        }
        return rows;
    }

    // What the box's first text row starts with, leading spaces aside, when its text starts with
    // '!' (the frame-off box's shell glyph, or a '!' the CLI has not yet taken as shell mode).
    public static readonly IReadOnlyList<string> Bang = [ShellGlyph, $"{Rail} {ShellGlyph}", $"{Rail}{ShellGlyph}"];

    static bool Has(string row, string part) => Parts(row).Contains(part);

    // The row a running turn draws in the footer's place (1.0.105's `LMe` with its activity
    // indicator): the vim mode and, in plan, autopilot or shell mode, the mode label, each with
    // a '·' after it; the spinner ("Working", the turn's intent, "Executing"); then Esc's hint
    // ("esc interrupt", "esc esc interrupt", "esc stop agents", "esc edit prompt", "esc again
    // to …") and, where the CLI offers it, "· <key> enqueue". No commands or sidebar hints. A
    // row with neither of the turn's own hints (a turn being cancelled drops them) is not taken
    // for it. With the hints hidden (`hideToggleHelp`) the idle footer is drawn empty, so no
    // reply is typed into an idle session there (refused, as a box with no footer); a turn's row
    // keeps its interrupt hint, which is not one of the hidden ones. CLI 1.0.106 uses Ctrl+C
    // for interrupt/stop agents without a draft (captured live); Esc remains for a draft or
    // a second-step hint. Keep both in the reader and the checks held up to each key.
    static bool Working(string row) => TurnHints().IsMatch(row);

    [System.Text.RegularExpressions.GeneratedRegex(@"\b(?:esc (?:esc )?(?:interrupt|stop agents|edit prompt|again to \S)|ctrl\+c (?:interrupt|stop agents|clear input))|\S \benqueue\b")]
    private static partial System.Text.RegularExpressions.Regex TurnHints();

    // What the footer under the prompt's box may carry (1.0.105's `oDo`): the sidebar hint, the
    // vim mode (`XDn`), the mode label (`Jlt`/`vEe`), the commands (`rDo`), the shell hint, and
    // the file and issue hints shown while the box holds text. A row with none of them is not
    // the footer.
    static bool IsFooter(string row) => Parts(row).Any(part => FooterParts.Contains(part));

    // #6307: why a box the screen shows did not read as Copilot's own, as a closed code for the host log, never screen text.
    public static string Unanchored(IReadOnlyList<string> rows, CopilotInputBoxState state)
    {
        if (!state.Complete) { return "cutOff"; }
        var below = state.Rows[^1].Row + 1;
        return below >= rows.Count ? "noFooterRow" : rows[below].Trim(' ').Length == 0 ? "blankFooter"
            : !Working(rows[below]) && !IsFooter(rows[below]) ? "notFooter"
            : rows.Skip(below + 1).Any(r => r.Trim(' ').Length > 0) ? "rowsBelow" : "anchored";
    }

    static readonly HashSet<string> FooterParts = new(StringComparer.Ordinal)
    {
        "\u2190 open sidebar", "/ commands", "? help", "@ files", "# issues", "esc exit shell mode", VimNormal, VimInsert,
        "Interactive", "interactive", "Shell", "shell", "Plan", "plan", "Autopilot", "autopilot", "autopilot (limited)",
    };

    const string VimNormal = "-- NORMAL --";
    const string VimInsert = "-- INSERT --";

    // Below this many columns a running turn's row drops its vim and mode labels (`V5.compact`).
    const int CompactWidth = 80;

    // Every rail box: '╻' over '┃' rows to '╹'. Its text is what follows each '┃'. Only ASCII
    // spaces are trimmed, here and in the plain box: they are the box's and the window's padding.
    // A no-break, figure, narrow or ideographic space is something typed, and trimmed with the
    // padding, a box holding only such spaces read as empty: a working box, which needs no
    // "/ commands" to be taken for empty, then had the reply added to that draft (#843 review,
    // Copilot 4477100469).
    // A box whose '┃' rows start at the window's first row is one cut off at the top (Complete
    // false): taller than the window, its top edge scrolled away.
    static List<(CopilotInputBox Box, string? Glyph, int Below, bool Complete)> Rails(IReadOnlyList<string> rows)
    {
        var found = new List<(CopilotInputBox, string?, int, bool)>();
        for (var i = 0; i < rows.Count; i++)
        {
            var complete = rows[i].TrimStart(' ').StartsWith(RailTop);
            if (!complete && !(i == 0 && rows[0].TrimStart(' ').StartsWith(Rail))) { continue; }
            var first = complete ? i + 1 : i;
            var end = first;
            while (end < rows.Count && rows[end].TrimStart(' ').StartsWith(Rail)) { end++; }
            if (end == first || end >= rows.Count || !rows[end].TrimStart(' ').StartsWith(RailBottom)) { continue; }
            var lines = Enumerable.Range(first, end - first).Select(r => rows[r].TrimStart(' ')[1..].Trim(' ')).ToList();
            found.Add((new CopilotInputBox(Held(rows, i, end), Text(lines)), null, end + 1, complete));
            i = end;
        }
        return found;
    }

    // Every box drawn without the frame: a row led by the prompt glyph between two '─' rules.
    static List<(CopilotInputBox Box, string? Glyph, int Below, bool Complete)> Plain(IReadOnlyList<string> rows)
    {
        var found = new List<(CopilotInputBox, string?, int, bool)>();
        for (var i = 0; i + 2 < rows.Count; i++)
        {
            if (!IsRule(rows[i])) { continue; }
            var first = rows[i + 1].TrimStart(' ');
            var glyph = first.StartsWith(Glyph, StringComparison.Ordinal) ? Glyph : first.StartsWith(ShellGlyph, StringComparison.Ordinal) ? ShellGlyph : null;
            if (glyph is null) { continue; }
            var end = i + 2;
            while (end < rows.Count && !IsRule(rows[end])) { end++; }
            if (end >= rows.Count) { continue; }
            var lines = new List<string> { first[glyph.Length..].Trim(' ') };
            lines.AddRange(Enumerable.Range(i + 2, end - i - 2).Select(r => rows[r].Trim(' ')));
            found.Add((new CopilotInputBox(Held(rows, i, end), Text(lines)), glyph, end + 1, true));
            i = end;
        }
        return found;
    }

    static bool IsRule(string row) => row.Trim(' ') is { Length: > 2 } r && r.All(c => c == Rule);

    // Whether the screen ends in a plain box (Plain): nothing under it but one row, its footer,
    // and blank rows. For launch's ready check, which cannot ask for a known footer: 1.0.125's
    // footer (" ● …") carries none of FooterParts.
    public static bool PlainAtBottom(IReadOnlyList<string> rows) =>
        Plain(rows).Any(b => !rows.Skip(b.Below + 1).Any(r => r.Trim(' ').Length > 0));

    // The box's lines, without the blank ones the box pads itself with at either end.
    static string Text(List<string> lines)
    {
        var start = lines.FindIndex(l => l.Length > 0);
        if (start < 0) { return ""; }
        var end = lines.FindLastIndex(l => l.Length > 0);
        return string.Join('\n', lines.GetRange(start, end - start + 1));
    }

    static List<ScreenRow> Held(IReadOnlyList<string> rows, int from, int to) => [.. Enumerable.Range(from, to - from + 1).Select(r => new ScreenRow(r, rows[r]))];
}
