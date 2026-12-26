using System.Globalization;
using System.Text;

namespace AgentBridge.Host.Delivery;

// One attach-write-detach on the session's console: Text as one burst of key events,
// then, if submitted, a pause and its submit keystroke, then a pause before the
// next send. This is exactly the shape agent-ha-bridge's ConsoleInjector.Send has
// delivered with for a long time; a whole form inside one attach lost its arrow keys
// and committed every field at its first option, so each send stays separate.
//
// Arrow keys travel inside Text as the VT sequences ESC [ A and ESC [ B, typed as
// characters, the way the old injector sends them and the CLI reads them.
//
// Expect, when set, makes the send conditional on the screen: inside the same attach, just
// before its first key, the worker reads those rows of the console's visible window and
// types nothing unless every one still reads exactly so (trailing spaces aside). A
// permission prompt's option is chosen by what the host read on screen a moment earlier;
// this proves the options, and which of them is highlighted, are unchanged when the key goes.
//
// Checks, when set, are made with Expect, in the same read: what rows say, without holding
// them exactly, where the rest of them changes on its own. Copilot's footer under its input
// box carries the box's mode (shell, vim normal) beside a spinner and hints that animate, and
// after the words are typed the box's first row is theirs (#843 review).
public sealed record KeySend(string Text, SubmitKey Submit, int EnterDelayMs, int PauseAfterMs, IReadOnlyList<ScreenRow>? Expect = null,
    IReadOnlyList<ScreenRowCheck>? Checks = null)
{
    public KeySend(string Text, bool Enter, int EnterDelayMs, int PauseAfterMs, IReadOnlyList<ScreenRow>? Expect = null,
        IReadOnlyList<ScreenRowCheck>? Checks = null)
        : this(Text, Enter ? SubmitKey.Enter : SubmitKey.None, EnterDelayMs, PauseAfterMs, Expect, Checks) { }

    public bool Enter { get => Submit == SubmitKey.Enter; init => Submit = value ? SubmitKey.Enter : Submit == SubmitKey.Enter ? SubmitKey.None : Submit; }
}

// A row of the console's visible window, counted from its top, and its text.
public sealed record ScreenRow(int Row, string Text);

public enum ScreenCheck
{
    // The row shows none of Values as one of its parts (ScreenParts.Of).
    WithoutParts,
    // The row contains at least one of Values.
    WithAny,
    // The row contains none of Values.
    WithNone,
    // Every row from Row to the window's last is blank: ASCII spaces at most, the window's
    // padding (Values unused). Row may be the window's height, where there is no row to check.
    BlankFrom,
    // The row, leading spaces aside, starts with none of Values.
    NotStartingWith,
    // The row contains none of Values, ignoring case.
    WithNoneIgnoreCase,
    // The console's cursor is on this row of the window, at the column Values names (one value, plain digits). An input box's
    // caret is the cursor, so its cell says what a row's text cannot: Claude Code's empty box shows a hint, and Copilot's a
    // placeholder, that read exactly as the same words typed, with the cursor at the box's first cell in one case and past the
    // words in the other (seen live, Dec 16: Claude Code 2.1.340 column 2 against 27; Copilot CLI 1.0.103 column 2 against 21).
    // The column is a display cell, never an index into the row's string (ScreenCell). Pair it with Expect on the rows it is
    // about, so a read taken while the CLI redraws fails on one or the other and types nothing.
    CursorAt,
}

// A cell of the console's visible window: the column, and the row counted from the window's top as ScreenRow's is.
// Column is the console's cursor X, a DISPLAY CELL, not an index into the row's text: after a character two cells wide (CJK,
// most emoji) the two differ, so the column expected after some words is their width in cells (as Composer.Cells counts it),
// never their Length (#8003 review, R7).
public readonly record struct ScreenCell(int Column, int Row);

// What a row of the console's visible window must say. The injector worker makes the same
// checks (AgentBridge.Injector, Program.Passes); the two must agree.
public sealed record ScreenRowCheck(int Row, ScreenCheck Kind, IReadOnlyList<string> Values)
{
    public static ScreenRowCheck Cursor(ScreenCell at) => new(at.Row, ScreenCheck.CursorAt, [at.Column.ToString(CultureInfo.InvariantCulture)]);

    // With the cursor as it was read with the rows. A cursor check without one (a read that gave none, a host before it) fails:
    // it is never taken as passed for want of a cursor.
    public bool Passes(IReadOnlyList<string> rows, ScreenCell? cursor) => Kind == ScreenCheck.CursorAt
        ? cursor is { } at && at.Row == Row && Values is [var column] && int.TryParse(column, NumberStyles.None, CultureInfo.InvariantCulture, out var wanted) && at.Column == wanted
        : Passes(rows);

    public bool Passes(IReadOnlyList<string> rows) => Kind == ScreenCheck.CursorAt ? false : Kind == ScreenCheck.BlankFrom
        ? rows.Skip(Row).All(r => r.Trim(' ').Length == 0)
        : Row < rows.Count && Kind switch
    {
        ScreenCheck.WithoutParts => !ScreenParts.Of(rows[Row]).Any(Values.Contains),
        ScreenCheck.WithAny => Values.Any(v => rows[Row].Contains(v, StringComparison.Ordinal)),
        ScreenCheck.WithNone => !Values.Any(v => rows[Row].Contains(v, StringComparison.Ordinal)),
        ScreenCheck.WithNoneIgnoreCase => !Values.Any(v => rows[Row].Contains(v, StringComparison.OrdinalIgnoreCase)),
        _ => !Values.Any(v => rows[Row].TrimStart(' ').StartsWith(v, StringComparison.Ordinal)),
    };
}

// A footer-like row's parts: split at its '·' separators and at runs of two or more spaces,
// each trimmed, the empty ones left out. The injector worker reads rows the same way.
public static class ScreenParts
{
    public static List<string> Of(string row) =>
        [.. row.Split('\u00B7').SelectMany(part => System.Text.RegularExpressions.Regex.Split(part, " {2,}")).Select(part => part.Trim()).Where(part => part.Length > 0)];
}

public sealed record KeyPlan(IReadOnlyList<KeySend> Sends)
{
    // Asked by the injector once it holds the typing slot, just before anything is typed (it may
    // have waited there behind another delivery): a reason to type nothing now, or null.
    public Func<string?>? Proceed { get; init; }

    // Asked again for the worker itself, once it is attached to the console and just before each send's screen read and
    // keys: a reason to type nothing, or null. Proceed is asked before the worker starts and attaches, which takes time; a
    // fence that must still hold when the key lands goes here too (#5993). The worker types only on the host's "go".
    public Func<string?>? Final { get; init; }

    // Hold the recognized composer and its safety checks, not unrelated output or animated footer text.
    public KeyPlan Pinned(AgentReplies.Composer box) => this with
        { Sends = [.. Sends.Select(s => s with { Expect = box.Rows, Checks = box.Checks })] };

    public const string Up = "\u001b[A";
    public const string Down = "\u001b[B";
    // A lone escape: the key itself, which a CLI tells from an arrow by nothing following it.
    public const string Escape = "\u001b";

    // What the worker reads on stdin: a header, then one line per send with the text as
    // base64 of its UTF-8, so nothing in it can be mistaken for the line format.
    // Older workers must refuse new submit keys, not silently treat them as no submit.
    public const string Header = SubmitKeys.Protocol;

    public string ToWorkerScript()
    {
        var script = new StringBuilder(Header).Append('\n');
        // A plan with a Final check says so first and "end" last: the host keeps stdin open to answer the worker.
        if (Final is not null) { script.Append("final\n"); }
        foreach (var send in Sends)
        {
            if (!Enum.IsDefined(send.Submit)) { throw new ArgumentException("Unknown submit key; no keys are sent."); }
            script.Append("send ")
                .Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(send.Text)))
                .Append(' ').Append(((int)send.Submit).ToString(CultureInfo.InvariantCulture))
                .Append(' ').Append(send.EnterDelayMs.ToString(CultureInfo.InvariantCulture))
                .Append(' ').Append(send.PauseAfterMs.ToString(CultureInfo.InvariantCulture));
            foreach (var expect in send.Expect ?? [])
            {
                script.Append(' ').Append(expect.Row.ToString(CultureInfo.InvariantCulture))
                    .Append(' ').Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(expect.Text)));
            }
            // A check: "~" (without parts), "+" (with any), "-" (with none), "_" (blank from here
            // down), "@" (the cursor at this column) or "^" (not starting with), its row,
            // then its values, one per line.
            foreach (var check in send.Checks ?? [])
            {
                script.Append(' ').Append(check.Kind switch { ScreenCheck.WithoutParts => '~', ScreenCheck.WithAny => '+', ScreenCheck.WithNone => '-', ScreenCheck.BlankFrom => '_', ScreenCheck.WithNoneIgnoreCase => '!', ScreenCheck.CursorAt => '@', _ => '^' })
                    .Append(check.Row.ToString(CultureInfo.InvariantCulture))
                    .Append(' ').Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Join('\n', check.Values))));
            }
            script.Append('\n');
        }
        if (Final is not null) { script.Append("end\n"); }
        return script.ToString();
    }

    // How long the worker will take, so the host can tell a hung worker from a slow plan.
    public TimeSpan Duration => TimeSpan.FromMilliseconds(Sends.Sum(s => (s.Submit != SubmitKey.None ? s.EnterDelayMs : 0) + s.PauseAfterMs));

    // For the log: what is pressed, never the words typed.
    public string Describe() => string.Join(" | ", Sends.Select(s =>
    {
        var keys = s.Text == Escape ? "esc"
            : s.Text.Replace(Up, "").Replace(Down, "").Replace(" ", "").Length == 0
            ? string.Join(' ', new[]
            {
                Count(s.Text, Up) is > 0 and var u ? $"{u}up" : null,
                Count(s.Text, Down) is > 0 and var d ? $"{d}down" : null,
                s.Text.EndsWith(' ') ? "space" : null,
            }.Where(k => k is not null))
            : $"{s.Text.Length} chars";
        var submit = s.Submit switch { SubmitKey.Enter => " enter", SubmitKey.Queue => " queue", SubmitKey.Tab => " tab", SubmitKey.Clear => " clear", _ => "" };
        return $"{keys}{submit}{(s.Expect is { Count: > 0 } || s.Checks is { Count: > 0 } ? " (if the screen still shows it)" : "")}".Trim();
    }));

    static int Count(string text, string what) => (text.Length - text.Replace(what, "").Length) / what.Length;
}

public static class InjectableText
{
    // What may be typed into a live terminal: every control character (C0 and C1, which
    // includes CR, LF, tab and escape) and every line or paragraph separator becomes a
    // space, so words can never submit a line early or smuggle a terminal sequence. A
    // lone surrogate becomes U+FFFD: it is not a character, and the CLI would mangle it.
    public static string Collapse(string text)
    {
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                result.Append(c).Append(text[++i]);
                continue;
            }
            if (char.IsSurrogate(c)) { result.Append('\uFFFD'); continue; }
            var category = char.GetUnicodeCategory(c);
            result.Append(category is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? ' ' : c);
        }
        return result.ToString();
    }

    // How two renderings of typed words are compared: whitespace runs are one space and
    // the ends are trimmed. The CLI may trim or reflow what it was given; anything more
    // than whitespace is a different answer.
    public static string Flatten(string text)
    {
        var result = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c)) { space = true; continue; }
            if (space && result.Length > 0) { result.Append(' '); }
            space = false;
            result.Append(c);
        }
        return result.ToString();
    }
}
