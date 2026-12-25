using System.Text.RegularExpressions;
using AgentBridge.Host.Core.Parsing;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery.Copilot;

// Whether the session's screen shows this ask_user form at the field the next keys are for
// (#510 review). A screen that has settled is not enough: a permission dialog that opens
// before its transcript entry is written is just as steady, and an Enter held to its rows
// would pick whatever it highlights. Nor is any form: an MCP server's elicitation is drawn
// the same way, and may have a field of the same name. So the rows a field's keys are held to
// must be this form, at that field, before they are bound.
//
// From Copilot CLI 1.0.105's cli-main.js (minified names; recheck them on a CLI update):
//   * The form (`MIo`) is a box drawn with its top and bottom rules alone (paddingX 1), its
//     first row inside "Copilot needs information." for ask_user (its source is
//     Copilot's own, `JD`); an MCP server's reads "<server> needs information.". Under the
//     heading, the question's message, wrapped by the renderer (`gVr`) wherever Unicode line
//     breaking allows, so a space may be missing where a row breaks, and nowhere else (Drawn).
//   * Then the fields (`Uxn`): with more than one, a tab bar (`Da`) naming each in order, on
//     one row (` <label> ` a column apart, the selected one `[<label>]` where colour is
//     unavailable); then only the
//     field being answered, its heading wrapped like the message: a list, a Yes/No or a multi-select
//     (`Dxn`, `Oxn`, `Nxn`) as `<title ?? name>:`, a text or number box (`Fxn`, `Lxn`) as
//     `<title ?? name>` with no colon (and " * <error>" beside it while its input is invalid).
//     The box itself is drawn between two rules or, with the CLI's prompt frame on, between
//     a row of "▄" and a row of "▀" (Box).
//     The bar shows every label only while they all fit across the window; otherwise it
//     shows those around the selected one, between arrows (`Da`, read in Bars). Whole, the bar
//     read at a field checks all the titles it shows. Windowed, it vouches for none of the
//     hidden titles: each later field's heading and hints are checked before its keys.
//     Copilot CLI 1.0.106 draws it as `_l`: whole where it fits the console less four columns, else the
//     most labels that fit around the selected one (`kHi`, any such run), else that label
//     alone however long it is, wrapped onto as many rows as it takes (Wrapped). Above the
//     form, 1.0.106 may draw its own strip ("Current Sessions Issues
//     ..."), outside the frame and not read.
//   * Under it, the key hints (`Ft`, joined by " · ", wrapping): "enter accept", "tab next"
//     unless at the last field, "shift+tab prev" unless at the first, "ctrl+d decline",
//     "esc cancel"; from 1.0.106, "esc clear" in its place while a text or number field holds
//     something (Esc then empties the field; Cancels).
//   * A permission prompt is a numbered list with a plain "1. Yes", drawn bare or inside a
//     box's sides (docs/host-answers.md), one of its options under the pointer; a form's
//     options are never numbered. `cxo` draws one prompt at a time in the session's prompt
//     place, so a live one replaces the form; one drawn against it is refused all the same.
// Each check Locate makes, named, so a refusal says which one failed (#1123): the reason the
// person reads is one sentence for several of them, and a refusal that could not be told
// apart from the log took a morning to trace to a question wrapped after a hyphen.
public enum FormCheck
{
    Shown,
    // Not exactly one heading of this form's own (none, as when its top is off the window, or two).
    Heading,
    // No row under the heading repeats the top's rule.
    BottomRule,
    // Something drawn under the form's frame.
    Under,
    // The rows under the heading do not read as the question's message.
    Message,
    // The tab bar does not name the fields as the CLI draws them at this field.
    Bar,
    // The form has no such field, or one the host cannot say how it is headed.
    Field,
    // The field being answered is not the one headed.
    FieldHeading,
    // The key hints do not say this field.
    Hints,
    // A permission prompt drawn in the form's place or against it.
    Prompted,
    // No heading because the form is taller than the window: only its bottom shows, closed by
    // its rule on the last row, this form's field heading and hints above it, and neither its
    // heading nor its top rule anywhere on screen (#1123, #1193). Refused all the same.
    Tall,
}

public static partial class CopilotFormScreen
{
    const string Heading = "Copilot needs information.";

    // Recognition only: neither result proves the box empty or authorizes a key.
    internal enum PinnedOtherView { Unrecognized, PlaceholderOrDraft, TextOrDraft }

    // The one pinned layout captured for 1.0.105: the open Other label inside the form,
    // followed immediately by the rail box below its bottom rule. The capture did not
    // distinguish the placeholder from an identical draft, or establish that a blank row
    // is empty. Other layouts and multi-row boxes remain unrecognized.
    internal static PinnedOtherView PinnedOther(IReadOnlyList<string> rows, CopilotForm form)
    {
        if (form.Fields is not [{ Kind: CopilotFieldKind.Choice }]) { return PinnedOtherView.Unrecognized; }
        var headed = Enumerable.Range(0, rows.Count).Where(r => Heads(rows, r)).ToList();
        if (headed.Count != 1) { return PinnedOtherView.Unrecognized; }
        var rule = rows[headed[0] - 1].TrimEnd(' ');
        var bottom = headed[0] + 1;
        while (bottom < rows.Count && rows[bottom].TrimEnd(' ') != rule) { bottom++; }
        if (bottom + 3 >= rows.Count || rows.Skip(bottom + 4).Any(r => r.Trim(' ').Length != 0)) { return PinnedOtherView.Unrecognized; }
        var frame = rows.Take(bottom + 1).ToList();
        if (Locate(frame, form, 0, out var field, out var hints) is not null) { return PinnedOtherView.Unrecognized; }
        if (frame.Skip(field + 1).Take(hints - field - 1).Count(r => r.Trim(' ') == "\u276F Other (type your answer below)") != 1)
        {
            return PinnedOtherView.Unrecognized;
        }
        var indent = rule.Length - rule.TrimStart(' ').Length;
        var width = rule.Length - indent;
        if (width < 2) { return PinnedOtherView.Unrecognized; }
        var prefix = new string(' ', indent);
        if (rows[bottom + 1].TrimEnd(' ') != prefix + "\u257B" + new string('\u2584', width - 1)
            || rows[bottom + 3].TrimEnd(' ') != prefix + "\u2579" + new string('\u2580', width - 1))
        {
            return PinnedOtherView.Unrecognized;
        }
        var textRow = rows[bottom + 2].TrimEnd(' ');
        var textPrefix = prefix + "\u2503 ";
        if (!textRow.StartsWith(textPrefix, StringComparison.Ordinal)) { return PinnedOtherView.Unrecognized; }
        var text = textRow[textPrefix.Length..];
        if (text.Length == 0 || text.Length > width - 2 || text.Any(char.IsControl)) { return PinnedOtherView.Unrecognized; }
        if (text != OtherPlaceholder && (OtherPlaceholder.StartsWith(text, StringComparison.Ordinal)
            || text.EndsWith('\u2026') && OtherPlaceholder.StartsWith(text[..^1], StringComparison.Ordinal)))
        {
            return PinnedOtherView.Unrecognized;
        }
        return text == "Type your answer..." ? PinnedOtherView.PlaceholderOrDraft : PinnedOtherView.TextOrDraft;
    }

    // #7947: the box an open Other takes its words in, as Copilot CLI 1.0.103 and 1.0.128 draw it (both captured live, Dec 16):
    // the session's own prompt row, between two full-width rules, straight under the form's bottom rule, the window ending there.
    //
    //     ❯ Other (type your answer below)
    //
    //     ↑/↓ select · enter accept · ctrl+d decline · esc cancel
    //    ────────────────────────────────
    //    ────────────────────────────────
    //    ❯ Type your answer...
    //    ────────────────────────────────
    //
    // The row's text cannot say whether the box is empty: the placeholder reads exactly as those words typed (#908's blocker).
    // The cursor can. It is the box's caret: at the box's first cell while the box is empty, past the words when they are a
    // draft, and one cell on after a single space (column 2, 21 and 3 in both versions). So Empty is the placeholder AND the
    // cursor at that first cell, read together; a read with no cursor proves nothing, and is not empty.
    // Held: the rows a send into the box is held to (the window's top through the field's heading, the Other label, the three
    // rules, the box row), as they read now.
    // The 1.0.105 rail box (PinnedOther) is another layout, and is not this one: null.
    public sealed record OtherBox(int Row, string Text, bool Empty, ScreenCell Start, int Width, IReadOnlyList<ScreenRow> Held)
    {
        // The cell the caret stands in after these words: a display cell, never an index (ScreenCell). Null when their width is not known.
        public ScreenCell? After(string words) => AgentReplies.Composer.Cells(words) is >= 0 and var cells ? new(Start.Column + cells, Row) : null;
        // The box row as it reads holding exactly these words.
        public string Holding(string words) => Pointer + " " + words;
    }

    const string Pointer = "❯";

    public static OtherBox? OpenOther(IReadOnlyList<string> rows, CopilotForm form, ScreenCell? cursor)
    {
        if (form.Fields is not [{ Kind: CopilotFieldKind.Choice }]) { return null; }
        var headed = Enumerable.Range(0, rows.Count).Where(r => Heads(rows, r)).ToList();
        if (headed.Count != 1 || headed[0] == 0) { return null; }
        var rule = rows[headed[0] - 1].TrimEnd(' ');
        // Full width from the left edge: the rail layout's rule is the same, its box is not.
        if (!IsRule(rule) || rule.Length != rule.TrimStart(' ').Length) { return null; }
        var bottom = headed[0] + 1;
        while (bottom < rows.Count && rows[bottom].TrimEnd(' ') != rule) { bottom++; }
        // The box's three rows are the window's last: anything under them is not this layout.
        if (bottom + 3 >= rows.Count || rows.Skip(bottom + 4).Any(r => r.Trim(' ').Length != 0)) { return null; }
        var frame = rows.Take(bottom + 1).ToList();
        if (Locate(frame, form, 0, out var field, out var hints) is not null) { return null; }
        var labels = Enumerable.Range(field + 1, hints - field - 1).Where(r => frame[r].Trim(' ') == Pointer + " Other (type your answer below)").ToList();
        if (labels.Count != 1) { return null; }
        if (rows[bottom + 1].TrimEnd(' ') != rule || rows[bottom + 3].TrimEnd(' ') != rule) { return null; }
        var row = rows[bottom + 2].TrimEnd(' ');
        // The pointer at the left edge, then nothing (the box holds only spaces) or one space and the text.
        if (row != Pointer && !row.StartsWith(Pointer + " ", StringComparison.Ordinal)) { return null; }
        var text = row.Length > 2 ? row[2..] : "";
        // One row only: a box whose words wrapped, or that the CLI cut with an ellipsis, is not read.
        if (text.Length > rule.Length - 3 || text.Any(char.IsControl) || text.EndsWith('…')) { return null; }
        var start = new ScreenCell(2, bottom + 2);
        // The window's top down to the field's heading (the question among them) are held too, so a replacement prompt is not answered
        // and a permission prompt drawn just above the form's top rule (which Locate refuses) is not typed past (#8009 review);
        // and the key hints down to the form's bottom rule, which Locate read, so a form whose hints changed is not typed into.
        return new(bottom + 2, text, text == OtherPlaceholder && cursor == start, start, rule.Length - 2,
            [.. Enumerable.Range(0, field + 1).Select(r => new ScreenRow(r, rows[r].TrimEnd(' '))),
                new(labels[0], rows[labels[0]].TrimEnd(' ')), .. Enumerable.Range(hints, bottom - hints).Select(r => new ScreenRow(r, rows[r].TrimEnd(' '))),
                new(bottom, rule), new(bottom + 1, rule), new(bottom + 2, row), new(bottom + 3, rule)]);
    }

    // Null when the rows show this form at field `index`; otherwise why not, said as a reason
    // for stopping before the next key. The parts are looked for in the order the CLI draws
    // them, each below the last.
    public static string? Showing(IReadOnlyList<string> rows, CopilotForm form, int index) => Locate(rows, form, index, out _, out _);

    // Whether the rows show this form at field `index` (Showing) with Esc's hint "esc cancel":
    // there one Esc cancels the form. Where it says "esc clear" (Copilot CLI 1.0.106, a text or
    // number field holding something), Esc only empties the field, so a reset's Esc is not sent.
    public static bool Cancels(IReadOnlyList<string> rows, CopilotForm form, int index)
    {
        var found = new Found();
        return Find(rows, form, index, found) is null && found.Cancels;
    }

    // Showing's reason, with the check that gave it and the screen's outline for the log: where
    // its rules and headings are and the row the check failed at, never what any row says.
    public static (string? Why, FormCheck Check, int Row, string Outline) Diagnose(IReadOnlyList<string> rows, CopilotForm form, int index)
    {
        var why = Locate(rows, form, index, out _, out _, out var check, out var at);
        return (why, check, at, Outline(rows, check, at));
    }

    static string Outline(IReadOnlyList<string> rows, FormCheck check, int at)
    {
        var rules = Enumerable.Range(0, rows.Count).Where(r => IsRule(rows[r])).Select(r => $"{r}:{Indent(rows[r])}+{rows[r].Trim(' ').Length}");
        var headings = Enumerable.Range(0, rows.Count).Where(r => Heads(rows, r));
        var blank = rows.Count(r => r.Trim(' ').Length == 0);
        var widest = rows.Count == 0 ? 0 : rows.Max(r => r.TrimEnd(' ').Length);
        return $"rows={rows.Count} widest={widest} blank={blank} rules=[{string.Join(',', rules)}] headings=[{string.Join(',', headings)}] check={Name(check)}{(at >= 0 ? $"@{at}" : "")}";
    }

    // A check's name as the log says it: stable, for whatever reads the log.
    public static string Name(FormCheck check) => check switch
    {
        FormCheck.Shown => "shown",
        FormCheck.Heading => "heading",
        FormCheck.BottomRule => "bottom-rule",
        FormCheck.Under => "under",
        FormCheck.Message => "message",
        FormCheck.Bar => "bar",
        FormCheck.Field => "field",
        FormCheck.FieldHeading => "field-heading",
        FormCheck.Hints => "hints",
        FormCheck.Tall => "tall",
        _ => "prompted",
    };

    static bool IsRule(string row) => row.Trim(' ') is { Length: > 0 } line && line.All(c => c == '\u2500');

    // The rows of the field being answered, strictly between its heading and the hints, where
    // what is typed into it is drawn; null when the rows do not show this form at that field.
    // Words are looked for here alone, the rows read as one so a long answer is found across the
    // rows it wraps onto: Copilot CLI 1.0.105 draws a text field's input (`Fxn`, `qc`) between a
    // rule above and below with no edge down either side, its first row "❯ " and the rest
    // indented, so no edge says which rows go together (#510 review, Trust on 8335427d). Counted
    // across the whole screen, a field titled "Data" over hints starting "enter" read "ae" across
    // the two, and the words "ae" typed between them hid it, so their Enter was never pressed
    // (Copilot 4480874526). The heading and hints are never part of it; it is less than the
    // whole screen, so it never shows words the screen does not. In an option list's rows, an
    // empty Other box's placeholder is read as the empty box it is: counted, it was the words
    // "answer" already showing before they were typed, and once they replaced it they showed no
    // more often, so their Enter was withheld (#510 review, Copilot 4482280064). Taken out of
    // every read alike, it can only make a box showing it read as empty, never words show that
    // are not there. A list's alone: a text or number box draws no placeholder, so there it was
    // an answer reading "Type your answer..." that was taken out, and its Enter withheld
    // (Copilot 4482568470). Kept while Other is refused (AnswerService), for the box a live
    // session takes Other's words in, which draws the same placeholder.
    public static List<string>? Input(IReadOnlyList<string> rows, CopilotForm form, int index)
    {
        if (Locate(rows, form, index, out var heading, out var hints) is not null) { return null; }
        var region = rows.Skip(heading + 1).Take(hints - heading - 1);
        return form.Fields[index].Kind == CopilotFieldKind.Choice ? [.. region.Select(Unplaceheld)] : [.. region];
    }

    // Whether the text or number field `index` shows exactly `words` in its input, and nothing
    // else (#1123 review): the box's two edges (Box), its first row "❯ " and the words, the
    // rows they wrap onto at the same column, read as the question is (Drawn) with only its
    // row-wrap tolerance, every character of the words compared from the column right after the
    // caret's "❯ " (never inferred from the words, so " OK" is not "OK"), leading spaces included.
    // A resume presses a field's Enter on nothing less: words edited at the machine since they
    // were typed can end the same way. False for any other field or layout, for words the box
    // cannot be read whole in (scrolled or clipped), with white space other than spaces, or
    // control characters, and for words ending in a space: a screen read does not show a row's
    // trailing spaces (the injector trims its padding), so they cannot be verified. A row that
    // does show one after the words is something else typed there. (An edit adding only
    // trailing spaces is the one change the screen cannot show; see docs/host-answers.md.)
    public static bool Holds(IReadOnlyList<string> rows, CopilotForm form, int index, string words)
    {
        var text = words;
        if (text.Trim(' ').Length == 0 || text.EndsWith(' ') || text.Any(c => char.IsControl(c) || (char.IsWhiteSpace(c) && c != ' '))) { return false; }
        if (!Box(rows, form, index, out var box, out var caret, out var width)) { return false; }
        var first = box[0].TrimEnd(' ');
        if (first.Length < caret + 3 || first[caret + 1] != ' ') { return false; }
        // The caret's two columns read as indent: the words start right after them, where the
        // rows they wrap onto do, and are read from that column exactly (anchor).
        List<string> drawn = [new string(' ', caret + 2) + box[0][(caret + 2)..], .. box.Skip(1)];
        if (drawn.LastOrDefault(r => r.Trim(' ').Length > 0) is not { } last || last.EndsWith(' ')) { return false; }
        var at = 0;
        return Drawn(drawn, ref at, text, width, caret + 2) && drawn.Skip(at).All(r => r.Trim(' ').Length == 0);
    }

    // Whether the text or number field `index` shows its input starting with `words`, read from
    // the column right after the caret's "❯ " (#1123 review): spaces typed at the machine into
    // an empty box do not show on a screen read (rows are trimmed), so the box passes Untouched,
    // but once the words are typed after them they do, and the words no longer start there. As
    // much of the words as the box's first row shows is compared, character for character; no
    // key is known to clear a box (CopilotPlanner), so a first pass withholds the Enter on any
    // other start. False for any other field or layout, and when the first row shows none of
    // the words (scrolled, say).
    public static bool Begins(IReadOnlyList<string> rows, CopilotForm form, int index, string words)
    {
        if (words.Length == 0 || !Box(rows, form, index, out var box, out var caret, out _)) { return false; }
        var first = box[0].TrimEnd(' ');
        if (first.Length < caret + 3 || first[caret + 1] != ' ') { return false; }
        var shown = first[(caret + 2)..];
        return shown.Length <= words.Length && string.CompareOrdinal(shown, 0, words, 0, shown.Length) == 0;
    }

    // Whether field `index` is drawn as it opens, nothing typed into it at the machine, before the
    // first key goes into it (#1123 review): keys typed into a box add to what is there, so a
    // local "9" and a remote "0" submitted "90". A text or number box must show its caret alone,
    // or, opening with its default typed in (Prefill), exactly that default (Holds, so one that
    // cannot be read whole, or ends in a space, is not taken as untouched). An option list's or
    // a Yes/No's keys walk from the top whatever row the caret was left on (CopilotPlanner.ToRow),
    // and nothing typed stays in one, so it is true for them; a checkbox list's ticks are not
    // read (docs/host-answers.md, "What no plan can see"). False on any screen that is not this
    // form at that field.
    public static bool Untouched(IReadOnlyList<string> rows, CopilotForm form, int index)
    {
        if (index < 0 || index >= form.Fields.Count || Locate(rows, form, index, out _, out _) is not null) { return false; }
        var field = form.Fields[index];
        if (field.Kind is not (CopilotFieldKind.Text or CopilotFieldKind.Number)) { return true; }
        if (field.Prefill is { } prefill) { return Shown(prefill).Any(text => Holds(rows, form, index, text)); }
        return Box(rows, form, index, out var box, out var caret, out _)
            && box[0].TrimEnd(' ').Length == caret + 1 && box.Skip(1).All(r => r.Trim(' ').Length == 0);
    }

    // A default as a box may draw it: a string as it is; a number as written, or as the CLI's
    // JavaScript prints it (3.0 as 3).
    static IEnumerable<string> Shown(System.Text.Json.JsonElement value)
    {
        if (value.ValueKind == System.Text.Json.JsonValueKind.String) { yield return value.GetString()!; yield break; }
        var raw = value.GetRawText();
        yield return raw;
        if (value.ValueKind == System.Text.Json.JsonValueKind.Number && value.TryGetDouble(out var d) && double.IsFinite(d)
            && d.ToString("R", System.Globalization.CultureInfo.InvariantCulture) is { } printed && printed != raw && !printed.Contains('E'))
        {
            yield return printed;
        }
    }

    // A text or number field's box at `index`: the rows between its two edges, the first
    // starting with the caret, the column the caret is at, and the width the words wrap at. The
    // CLI draws the box (`Ud`, `iVn` in 1.0.106 and 1.0.107) one of two ways: between two rules
    // (`borderStyle: "single"`, sides off) with the caret at the rule's first column; or, while
    // its prompt frame is on (`PROMPT_FRAME`, which a CLI may have on with no setting of the
    // person's, as on the machines #1123 was reported from; `COPILOT_PROMPT_FRAME=1`/`0` forces
    // it), between a row of "▄" and a row of "▀" as wide, sides off, the caret one column in
    // (`paddingLeft: 1`). Exactly one such pair, and no other edge of either kind in the field,
    // or it is no box: read as one that is not there, an empty box was taken for one already
    // typed into, and the field refused (#1123).
    static bool Box(IReadOnlyList<string> rows, CopilotForm form, int index, out List<string> box, out int caret, out int width)
    {
        (box, caret, width) = ([], -1, 0);
        if (index < 0 || index >= form.Fields.Count || form.Fields[index].Kind is not (CopilotFieldKind.Text or CopilotFieldKind.Number)) { return false; }
        if (Locate(rows, form, index, out var heading, out var hints) is not null) { return false; }
        var region = rows.Skip(heading + 1).Take(hints - heading - 1).ToList();
        var rules = Enumerable.Range(0, region.Count).Where(r => IsRule(region[r])).ToList();
        var tops = Enumerable.Range(0, region.Count).Where(r => IsEdge(region[r], '\u2584')).ToList();
        var bottoms = Enumerable.Range(0, region.Count).Where(r => IsEdge(region[r], '\u2580')).ToList();
        int top, bottom, pad;
        if (rules.Count == 2 && tops.Count == 0 && bottoms.Count == 0) { (top, bottom, pad) = (rules[0], rules[1], -1); }
        else if (rules.Count == 0 && tops.Count == 1 && bottoms.Count == 1
            && Indent(region[tops[0]]) == Indent(region[bottoms[0]]) && region[tops[0]].TrimEnd(' ').Length == region[bottoms[0]].TrimEnd(' ').Length)
        {
            (top, bottom, pad) = (tops[0], bottoms[0], 1);
        }
        else { return false; }
        if (bottom - top < 2) { return false; }
        box = region.GetRange(top + 1, bottom - top - 1);
        var first = box[0].TrimEnd(' ');
        caret = first.IndexOf('\u276F');
        if (caret < 0 || first[..caret].Trim(' ').Length != 0) { return false; }
        if (pad >= 0 && caret != Indent(region[top]) + pad) { return false; }
        // The words fill the box less the caret's two columns and its right padding (one more
        // inside the frame, `paddingRight: 1` on both sides of its edges).
        width = Math.Max(1, region[top].TrimEnd(' ').Length - caret - 2 - Math.Max(pad, 0));
        return true;
    }

    // A row of one half block alone, as the prompt frame's top ("▄") or bottom ("▀") edge.
    static bool IsEdge(string row, char block) => row.Trim(' ') is { Length: > 0 } line && line.All(c => c == block);

    static string? Locate(IReadOnlyList<string> rows, CopilotForm form, int index, out int fieldHeading, out int hintsStart) =>
        Locate(rows, form, index, out fieldHeading, out hintsStart, out _, out _);

    static string? Locate(IReadOnlyList<string> rows, CopilotForm form, int index, out int fieldHeading, out int hintsStart, out FormCheck check, out int failedAt)
    {
        var found = new Found();
        var why = Find(rows, form, index, found);
        (fieldHeading, hintsStart, check, failedAt) = why is null ? (found.Heading, found.Hints, FormCheck.Shown, -1) : (-1, -1, found.Check, found.Row);
        return why;
    }

    // What Find found: the field's heading and hints row, or the check that failed and where.
    sealed class Found
    {
        public int Heading = -1, Hints = -1, Row = -1;
        public bool Cancels;
        public FormCheck Check = FormCheck.Shown;

        public string Fail(FormCheck check, int row, string reason)
        {
            (Check, Row) = (reason == Prompted ? FormCheck.Prompted : check, row);
            return reason;
        }
    }

    const string Prompted = "a permission prompt showed on the session's screen in place of the question's form";
    const string NotForm = "the session's screen no longer showed the question's form";

    // The tab bar under the question names other fields, or reads as no bar the CLI draws at
    // this field. A form at this point has its own heading and the question's message, so this
    // is seldom a form gone; it was said so, and a bar too long for its row was read as one (#1123).
    const string Unchecked = "the session's tab bar did not name the question's fields as the form draws them at this field; answer at the machine";
    const string Under = "something other than the question's form was drawn under it on the session's screen";

    // A form taller than the session's window (Tall): the CLI shows only its bottom, so the
    // heading that says who asks and the start of the question are off the screen, and nothing
    // on it says the form is this question. Copilot CLI drew a three-field form under a
    // 24-row question so in a 120 by 30 console, read with the injector (#1123, #1193); the
    // owner's answers were refused as the form gone. A taller window shows it whole.
    static string Tall =>
        $"This question is taller than the session window, so {Product.Name} cannot check it. Make the window taller, or answer it at the machine.";

    // Tall past the first field: earlier fields are already entered, and the reason is set
    // inside a sentence that says so and to finish at the machine.
    static string TallLater => $"the question's form grew taller than the session window, so {Product.Name} could not check its next field";

    // The row of this form's field heading when the rows read as the bottom of a form whose
    // top is off the window: the last row drawn is a rule, no row above repeats it (the form's
    // top rule would), and above it one of this form's field headings over the hints that
    // field draws. -1 otherwise. It only names a refusal, never lets a key go: the question
    // the rows belong to cannot be read.
    static int Clipped(IReadOnlyList<string> rows, CopilotForm form)
    {
        var last = rows.Count - 1;
        while (last >= 0 && rows[last].Trim(' ').Length == 0) { last--; }
        if (last < 0 || !IsRule(rows[last])) { return -1; }
        var rule = rows[last].TrimEnd(' ');
        if (rows.Take(last).Any(r => r.TrimEnd(' ') == rule)) { return -1; }
        var frame = rows.Take(last).ToList();
        for (var r = 0; r < frame.Count; r++)
        {
            for (var i = 0; i < form.Fields.Count; i++)
            {
                var field = form.Fields[i];
                var at = r;
                if (field.Label is null || !Drawn(frame, ref at, Headed(field), rule.Trim(' ').Length - 2)) { continue; }
                if (Hints(frame, at, i, form.Fields.Count, field.Kind is CopilotFieldKind.Text or CopilotFieldKind.Number) is not null) { return r; }
            }
        }
        return -1;
    }

    static string? Find(IReadOnlyList<string> rows, CopilotForm form, int index, Found found)
    {
        var headed = Enumerable.Range(0, rows.Count).Where(r => Heads(rows, r)).ToList();
        if (headed.Count == 0 && form.QuestionVerified) { return Focused(rows, form, index, found); }
        if (headed.Count == 0 && !CopilotPermissionScreen.Ends(rows, rows.Count) && Clipped(rows, form) is >= 0 and var clipped) { return found.Fail(FormCheck.Tall, clipped, index > 0 ? TallLater : Tall); }
        if (headed.Count != 1) { return found.Fail(FormCheck.Heading, headed.Count > 1 ? headed[1] : -1, CopilotPermissionScreen.Ends(rows, rows.Count) ? Prompted : NotForm); }
        // The form's frame closes with the top's own rule again (`MIo`), and the frame is the
        // last thing drawn: the CLI draws a prompt (`ekn`, an elicitation among them) in place of
        // its input box and that box's footer, so nothing is under a form it is showing. Read to
        // the end of the screen, the hints could be another form's (an MCP server's elicitation
        // drawn under it), and an input drawn there (a shell's) was not looked at, though keys go
        // to whichever is live (#510 review, Copilot 4479698033). Everything after this is read
        // inside the frame.
        var top = rows[headed[0] - 1].TrimEnd(' ');
        var bottom = headed[0] + 1;
        while (bottom < rows.Count && rows[bottom].TrimEnd(' ') != top) { bottom++; }
        if (bottom >= rows.Count) { return found.Fail(FormCheck.BottomRule, -1, CopilotPermissionScreen.Ends(rows, rows.Count) ? Prompted : NotForm); }
        if (rows.Skip(bottom + 1).Any(r => r.Trim(' ').Length > 0)) { return found.Fail(FormCheck.Under, bottom + 1, CopilotPermissionScreen.Ends(rows, rows.Count) ? Prompted : Under); }
        var frame = rows;
        rows = [.. rows.Take(bottom)];
        var at = headed[0] + 1;
        // The whole question, as drawn: its lines, each wrapped onto as many rows as it takes
        // (Drawn). Copilot CLI 1.0.105's renderer (`gVr`) breaks a line wherever Unicode line
        // breaking allows (`lineBreakPositions`), not only at a space: after a hyphen, between
        // CJK characters, inside a word too long for a row. Joined with a space, "from ag-" over
        // "agent-bridge-ops" read "ag- agent", and every answer to that question was refused, the
        // form steady on screen (#1123, #848). Only where a row breaks may a space be missing;
        // every space inside a row is the question's own, so "Now here" is never "Nowhere". The
        // rows are read as drawn, never with their spaces evened out: the question is read two
        // ways the CLI could draw it (runs of white space as one, or as written), the rows not.
        if (Lines(form.Message, Collapse) is { Length: > 0 } message)
        {
            var (from, columns) = (Next(rows, at), top.Trim(' ').Length - 2);
            at = from;
            var shown = Drawn(rows, ref at, message, columns);
            if (!shown && AsWritten(form.Message) is { } written && written != message)
            {
                var again = from;
                if (Drawn(rows, ref again, written, columns)) { (shown, at) = (true, again); }
            }
            if (!shown) { return found.Fail(FormCheck.Message, at, NotForm); }
        }
        if (index < 0 || index >= form.Fields.Count) { return found.Fail(FormCheck.Field, -1, "the question's form has no such field"); }
        if (form.Fields.Any(f => f.Label is null))
        {
            var unheaded = form.Fields.First(f => f.Label is null);
            return found.Fail(FormCheck.Field, -1, $"the host cannot tell how the form heads its field \"{unheaded.Name}\", so it cannot see that the form shows it");
        }
        var label = form.Fields[index].Label!;
        var off = $"the form on the session's screen was not at the field \"{label}\"";
        var heading = Headed(form.Fields[index]);
        if (form.Fields.Count > 1)
        {
            // Read exactly as `Da` draws it at this field (Bars): each label as it is,
            // brackets in a title included, its spaces and the gaps between labels too, so two
            // titles are never read as one ("Now here" is not "Nowhere"), nor one as two. The
            // bar fits itself to the console's width less four columns (`$fn`), within the
            // frame, so a bar that fits is drawn on one row.
            // Too wide for the console, it shows only the labels around the field being
            // answered, between arrows. Copilot CLI 1.0.106's bar (`_l`, window `kHi`) shows the
            // field's label alone where not even two fit, however long it is, and a title wider
            // than the row wraps onto as many rows as it takes, the arrows beside its middle row
            // (Wrapped); read as one row, it was no form at all (#1123).
            at = Next(rows, at);
            string[] labels = [.. form.Fields.Select(f => f.Label!)];
            // A wide form's bar is drawn windowed (the labels around the field between arrows, or
            // the field's own label alone, wrapped over rows): how the CLI draws any form whose
            // titles do not fit the console, not a sign it is another one. It was refused as
            // too long to check, so a nine-field card of ordinary titles (about 40 to 80
            // characters) could never be answered, and the reason blamed the titles (#1554).
            // What names the field is the window holding its label (Bars, Wrapped), the
            // question's message above and the field's heading and hints below, each read before
            // that field's keys. A form differing only in a title the window hides reads the same
            // here; the bar reaches that title at a later field, whose heading is read before
            // its keys (#1137 review).
            if (at < rows.Count && Bars(labels, index).ContainsKey(rows[at].Trim(' '))) { at++; }
            else if (at < rows.Count && Wrapped(rows, at, labels, index) is var after and > 0) { at = after; }
            else { return found.Fail(FormCheck.Bar, at, Unchecked); }
        }
        // The heading as drawn, its spaces read as they are: with no tab bar (a form of one
        // field), "Pick  one:" or "Pick\u00A0one:" is another form's, not "Pick one:" (#1137
        // review). Long headings wrap just as the message does (#2190); accepting the bar
        // alone left these forms refused at their heading. Keep the input below its last row.
        at = Next(rows, at);
        var (headingFrom, width) = (at, top.Trim(' ').Length - 2);
        if (!Drawn(rows, ref at, heading, width)) { return found.Fail(FormCheck.FieldHeading, at, off); }
        // A space hidden at a wrap can make different middle titles read alike in both the
        // bar and heading. Their hints are identical too; a repaint is not proof of moving on.
        if (Ambiguous(rows, form, index, headingFrom, at, width))
        {
            return found.Fail(FormCheck.FieldHeading, headingFrom, "the field heading on the session's screen could name more than one field; answer it at the machine");
        }
        if (Hints(rows, at, index, form.Fields.Count, form.Fields[index].Kind is CopilotFieldKind.Text or CopilotFieldKind.Number) is not var (start, end, cancels))
        {
            return found.Fail(FormCheck.Hints, at, off);
        }
        (found.Heading, found.Hints, found.Cancels) = (at - 1, start, cancels);
        // A permission prompt drawn against the form: one ending just above its frame, read by
        // its structure (CopilotPermissionScreen.Ends), not by any row of the session's output
        // above it reading "1. Yes", which refused every answer to a form under an agent's
        // numbered list (#510 review, Copilot 4484009805); or any "1. Yes" row inside the frame
        // below its hints, where the form draws nothing of its own. What is inside the form
        // above that (an option, or words typed into a field, reading "1. Yes") is the form's
        // own.
        return CopilotPermissionScreen.Ends(frame, headed[0] - 1) || rows.Skip(end + 1).Any(Permission) ? found.Fail(FormCheck.Prompted, end + 1, Prompted) : null;
    }

    static bool Ambiguous(IReadOnlyList<string> rows, CopilotForm form, int index, int from, int end, int width) =>
        index > 0 && index < form.Fields.Count - 1 && Enumerable.Range(1, form.Fields.Count - 2).Any(other =>
        {
            var at = from;
            return other != index && form.Fields[other].Label is not null
                && Drawn(rows, ref at, Headed(form.Fields[other]), width) && at == end;
        });

    // The pending main-agent call verifies the question, not which form currently receives
    // keys. Visible elicitation and field evidence must still identify the focused input.
    static string? Focused(IReadOnlyList<string> rows, CopilotForm form, int index, Found found)
    {
        if (CopilotPermissionScreen.Ends(rows, rows.Count)) { return found.Fail(FormCheck.Prompted, -1, Prompted); }
        var bottom = rows.Count - 1;
        while (bottom >= 0 && rows[bottom].Trim(' ').Length == 0) { bottom--; }
        if (bottom < 0 || !IsRule(rows[bottom])) { return found.Fail(FormCheck.BottomRule, bottom, NotForm); }
        var rule = rows[bottom].TrimEnd(' ');
        // A visible top rule with another elicitation's heading is not a clipped Copilot form.
        if (rows.Take(bottom).Any(r => r.TrimEnd(' ') == rule)) { return found.Fail(FormCheck.Heading, -1, NotForm); }
        if (index < 0 || index >= form.Fields.Count || form.Fields[index].Label is null) { return found.Fail(FormCheck.Field, -1, NotForm); }
        var field = form.Fields[index];
        var frame = rows.Take(bottom).ToList();
        var typed = field.Kind is CopilotFieldKind.Text or CopilotFieldKind.Number;
        if (Hints(frame, 0, index, form.Fields.Count, typed) is not var (start, end, cancels))
        {
            return found.Fail(FormCheck.Hints, -1, NotForm);
        }
        if (frame.Skip(end + 1).Any(r => r.Trim(' ').Length > 0))
        {
            return found.Fail(FormCheck.Under, end + 1, frame.Skip(end + 1).Any(Permission) ? Prompted : Under);
        }
        var width = rule.Trim(' ').Length - 2;
        var inputTop = Enumerable.Range(0, Math.Max(0, start - 1)).FirstOrDefault(r =>
            (IsRule(frame[r]) || IsEdge(frame[r], '\u2584')) && CaretRow().IsMatch(frame[r + 1]), -1);
        var inputEnd = start - 1;
        while (inputEnd >= 0 && frame[inputEnd].Trim(' ').Length == 0) { inputEnd--; }
        if (!typed && (inputTop >= 0 || inputEnd >= 0 && (IsRule(frame[inputEnd]) || IsEdge(frame[inputEnd], '\u2580'))))
        {
            return found.Fail(FormCheck.FieldHeading, inputEnd, NotForm);
        }
        var anchor = Indent(rule) + 1;
        var contentTop = inputTop;
        if (!typed)
        {
            contentTop = inputEnd + 1;
            while (contentTop > 0 && (Indent(frame[contentTop - 1]) >= anchor + 2
                || Indent(frame[contentTop - 1]) == anchor && CaretRow().IsMatch(frame[contentTop - 1])))
            {
                contentTop--;
            }
            if (contentTop == inputEnd + 1) { return found.Fail(FormCheck.FieldHeading, -1, NotForm); }
        }
        // Numbered options belong to this input, not to a permission above it.
        if (Enumerable.Range(1, Math.Max(0, contentTop)).Any(before => CopilotPermissionScreen.Ends(frame, before)))
        {
            return found.Fail(FormCheck.Prompted, -1, Prompted);
        }
        var headings = new List<int>();
        var headingFrom = contentTop;
        for (var r = 0; r < start; r++)
        {
            if (Indent(frame[r]) != anchor) { continue; }
            if (!typed && r < contentTop && form.Fields.Where((_, i) => i != index).Any(other =>
            {
                var after = r;
                return other.Label is not null && Drawn(frame, ref after, Headed(other), width, anchor) && after <= contentTop;
            })) { return found.Fail(FormCheck.FieldHeading, r, NotForm); }
            var at = r;
            if (!Drawn(frame, ref at, Headed(field), width, anchor) || at > start) { continue; }
            if (Ambiguous(frame, form, index, r, at, width)) { return found.Fail(FormCheck.FieldHeading, r, NotForm); }
            // Neither question text nor an indented option is the heading immediately above the input.
            if (at == contentTop) { headings.Add(at - 1); headingFrom = Math.Min(headingFrom, r); }
        }
        if (headings.Count > 1) { return found.Fail(FormCheck.FieldHeading, headings[1], NotForm); }
        // A verified field title may itself end with the elicitation suffix, including across a wrap.
        var conflicting = Enumerable.Range(0, Math.Max(0, headingFrom)).FirstOrDefault(r =>
            OtherElicitation(frame, r, anchor, width), -1);
        if (conflicting >= 0)
        {
            return found.Fail(FormCheck.Heading, conflicting, "the visible elicitation heading belongs to another tool; answer at the machine");
        }
        // A headingless list's hints must identify one list field: a local Tab is not
        // recorded in the host's committed-field count.
        if (headings.Count == 0 && (typed || frame.Take(start).Any(r =>
            Indent(r) == Indent(rule) + 1 && r.TrimEnd(' ').EndsWith(':') && !r.TrimStart(' ').StartsWith('\u276F'))))
        {
            return found.Fail(FormCheck.FieldHeading, -1, NotForm);
        }
        if (headings.Count == 0 && Enumerable.Range(0, form.Fields.Count).Any(other =>
            other != index && form.Fields[other].Kind is not (CopilotFieldKind.Text or CopilotFieldKind.Number)
                && Hints(frame, 0, other, form.Fields.Count, typed: false) is not null))
        {
            return found.Fail(FormCheck.FieldHeading, -1, "the headingless option list could be at more than one field; answer at the machine");
        }
        (found.Heading, found.Hints, found.Cancels) = (headings.SingleOrDefault(-1), start, cancels);
        return null;
    }

    static bool OtherElicitation(IReadOnlyList<string> rows, int end, int anchor, int width)
    {
        if (Indent(rows[end]) < anchor || rows[end].Trim(' ').Length == 0) { return false; }
        var from = end;
        while (from > 0 && Indent(rows[from - 1]) >= anchor && rows[from - 1].Trim(' ').Length > 0) { from--; }
        const string suffix = " needs information.";
        var p = suffix.Length;
        for (var r = end; r >= from && p > 0; r--)
        {
            var row = rows[r].TrimEnd(' ');
            for (var c = row.Length - 1; c >= anchor && p > 0; c--)
            {
                if (row[c] != suffix[p - 1]) { return false; }
                p--;
            }
            // The renderer may omit a space only where it wraps a row.
            if (p > 0 && suffix[p - 1] == ' ') { p--; }
        }
        if (p > 0) { return false; }
        var at = from;
        // A suffix is enough to refuse, but only the complete heading proves Copilot.
        return !Drawn(rows, ref at, Heading, width, anchor) || at != end + 1;
    }

    static bool Permission(string row) => PermissionRow().IsMatch(row);

    // A form's own heading: the first row inside its frame (`MIo`: a box drawn with its top and
    // bottom borders alone, paddingX 1, the heading first in it), so right under a row of the
    // top border's rule and one column in from it. Not any row that reads so: the question, a
    // field's title and an option are drawn inside the frame, under the heading or a blank row,
    // or as one of a list's rows at the list's own indent. Counted wherever they read so, they
    // refused a valid answer, and an option that started highlighted ("❯" before it) read so
    // only once the keys had moved off it, so the Enter was withheld from a part-typed field
    // (#510 review, Copilot 4478963305). Two forms on screen still have two headings.
    static bool Heads(IReadOnlyList<string> rows, int r)
    {
        if (r == 0 || rows[r].Trim(' ') != Heading) { return false; }
        var rule = rows[r - 1].TrimEnd(' ');
        var line = rule.TrimStart(' ');
        return line.Length > 0 && line.All(c => c == '\u2500') && Indent(rows[r]) == rule.Length - line.Length + 1;
    }

    static int Indent(string row) => row.Length - row.TrimStart(' ').Length;

    // Every way the tab bar (`Da`) can draw the form's labels at field `index`, as its row reads
    // with its ends trimmed, each with whether it is windowed. Each label ` <label> ` (`wlo`), the
    // field being answered `[<label>]` where colour is unavailable, one column between them.
    // Every label while they all fit across the console (`$fn` counts how many do around the
    // selected one); otherwise `n` of them, the window `Hfn` centres on the selected one (from
    // `index - n / 2`, kept inside the list), "← " before it when labels are hidden on the left
    // and " →" after it when on the right. A window is one of these alone: the selected field in
    // it, the arrows saying exactly which ends are hidden, and the labels in it in the form's
    // order; read so, it is the bar at this field. Six long
    // titles at 102 columns showed two and "→" (#1123). Copilot CLI 1.0.106's bar (`_l`) picks
    // its window (`kHi`) as the most labels that fit, trying starts outward from the centred one,
    // so any run of labels holding the selected one may be drawn: each is listed. A label with
    // an arrow of its own could read as a window it is not, so such a form's bar is taken only
    // whole.
    static Dictionary<string, bool> Bars(IReadOnlyList<string> labels, int index)
    {
        string Run(int start, int end, bool mark) =>
            string.Join(" ", labels.Skip(start).Take(end - start).Select((l, i) => mark && start + i == index ? $"[{l}]" : $" {l} "));
        var bars = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            [Run(0, labels.Count, false).Trim(' ')] = false,
            [Run(0, labels.Count, true).Trim(' ')] = false,
        };
        if (Arrowed(labels)) { return bars; }
        for (var n = 1; n < labels.Count; n++)
        {
            for (var start = Math.Max(0, index - n + 1); start <= Math.Min(index, labels.Count - n); start++)
            {
                var end = start + n;
                foreach (var mark in new[] { false, true })
                {
                    bars.TryAdd(((start > 0 ? "\u2190 " : "") + Run(start, end, mark) + (end < labels.Count ? " \u2192" : "")).Trim(' '), true);
                }
            }
        }
        return bars;
    }

    static bool Arrowed(IReadOnlyList<string> labels) =>
        labels.Any(l => l.Contains('\u2190', StringComparison.Ordinal) || l.Contains('\u2192', StringComparison.Ordinal));

    // Whether the rows from `at` up to the next blank row are Copilot CLI 1.0.106's bar at field
    // `index` showing its label alone, wider than its row (`kHi` falls back to the selected label
    // however long it is): the label (`[<label>]` without colour) wrapped onto two rows or more,
    // "← " on one of them exactly when fields come before it, and " →" ending one exactly when
    // fields come after it (Ink centres the arrows beside the label's rows). Each row's words in
    // order, a space or none where a row breaks (a word longer than the row is cut anywhere).     The row
        // after the bar, or -1. 120 columns and three titles of full sentences showed it, the
        // reason saying the form had gone (#1123).
    static int Wrapped(IReadOnlyList<string> rows, int at, IReadOnlyList<string> labels, int index)
    {
        if (Arrowed(labels)) { return -1; }
        var pieces = new List<string>();
        var (lefts, rights) = (0, 0);
        // The bar's rows are read up to a blank row, or to any row after which they read so: the
        // heading may follow with no blank row between.
        for (var r = at; r < rows.Count && rows[r].Trim().Length > 0; r++)
        {
            var piece = rows[r].Trim(' ');
            if (piece.StartsWith('\u2190')) { (piece, lefts) = (piece[1..].TrimStart(' '), lefts + 1); }
            if (piece.EndsWith('\u2192')) { (piece, rights) = (piece[..^1].TrimEnd(' '), rights + 1); }
            if (piece.Length == 0) { return -1; }
            pieces.Add(piece);
            if (pieces.Count >= 2 && lefts == (index > 0 ? 1 : 0) && rights == (index < labels.Count - 1 ? 1 : 0)
                && (Reads(pieces, labels[index]) || Reads(pieces, $"[{labels[index]}]")))
            {
                return r + 1;
            }
        }
        return -1;

        static bool Reads(List<string> pieces, string text)
        {
            var p = 0;
            for (var i = 0; i < pieces.Count; i++)
            {
                if (i > 0 && p < text.Length && text[p] == ' ') { p++; }
                if (pieces[i].Length > text.Length - p || string.CompareOrdinal(text, p, pieces[i], 0, pieces[i].Length) != 0) { return false; }
                p += pieces[i].Length;
            }
            return p == text.Length;
        }
    }

    // The field's heading as drawn (CopilotFieldSchema.Heading).
    static string Headed(CopilotField field) =>
        CopilotFieldSchema.Heading(field.Label!, field.Kind is CopilotFieldKind.Text or CopilotFieldKind.Number);

    // Why two of the form's fields could not be told apart on screen, or null
    // (CopilotFieldSchema.Alike, which QuestionMapper lists for the machine too).
    public static string? Ambiguous(CopilotForm form) =>
        CopilotFieldSchema.Alike([.. form.Fields.Select(f => f.Label is null ? null : Headed(f))]) is { } i
            ? $"two of this question's fields are headed \"{form.Fields[i].Label}\", and the host cannot tell on screen which of them the form is at; answer it at the machine"
            : null;

    // The form's key hints, below `from`: accept, decline and Esc's always, and with more than
    // one field, next and prev as the field's place says. Read from the hints row alone, never
    // from the question or what is typed into the field, either of which may say "tab next".
    // Esc's is "esc cancel", or from Copilot CLI 1.0.106 on "esc clear" while a text or number
    // field holds something (`Dwt`: Esc then empties the field, and cancels nothing). Read as
    // "esc cancel" alone, every typed answer's Enter was withheld on 1.0.106, its words on
    // screen (#1123). `typed`: whether the field is a text or number box, the only kind that
    // says "esc clear". The hints row's first and last rows, and whether Esc cancels the form,
    // or null when the hints do not say this field.
    static (int Start, int End, bool Cancels)? Hints(IReadOnlyList<string> rows, int from, int index, int count, bool typed)
    {
        if (HintParts(rows, from) is not ({ } parts, var start, var end)) { return null; }
        var (cancel, clear) = (parts.Contains("esc cancel"), parts.Contains("esc clear"));
        if (!parts.Contains("enter accept") || !parts.Contains("ctrl+d decline") || cancel == clear || (clear && !typed)) { return null; }
        return count <= 1 || (parts.Contains("tab next") == index < count - 1 && parts.Contains("shift+tab prev") == index > 0) ? (start, end, cancel) : null;
    }

    // What `Ft` can say under the form (`Uxn`'s hints), each "<key> <action>".
    static readonly HashSet<string> HintItems = new(
    [
        "\u2191/\u2193 select", "\u2191/\u2193 adjust", "space toggle", "enter accept", "tab next", "shift+tab prev",
        "ctrl+d decline", "esc cancel", "esc clear",
    ], StringComparer.Ordinal);

    // The hints row's parts: the last row below `from` whose rows up to three above it end the
    // hints ("esc cancel"), and the rows it wrapped from just above it, as far up as every part
    // read is one of the hints. Null when there is no such row. The renderer breaks a row
    // wherever line breaking allows, a hint's own words or a hint itself included: joined with
    // a space, "esc" over "cancel" or "esc can" over "cel" were not the hints, and every answer
    // in a narrow window was refused (#910). Where a row breaks, a space may be missing (Hint);
    // inside a row, every space is read as drawn, so "enteraccept" is not "enter accept".
    static (List<string> Parts, int Start, int End)? HintParts(IReadOnlyList<string> rows, int from)
    {
        for (var end = rows.Count - 1; end >= from; end--)
        {
            if (rows[end].Trim().Length == 0) { continue; }
            var first = Math.Max(from, end - 3);
            if (Hint(Joined(rows, first, end).Split('\u00B7')[^1]) is not ("esc cancel" or "esc clear")) { continue; }
            for (var start = first; start <= end; start++)
            {
                if (rows[start].Trim().Length == 0) { continue; }
                var parts = Joined(rows, start, end).Split('\u00B7').Select(Hint).ToList();
                if (parts.All(p => p is not null)) { return ([.. parts.OfType<string>()], start, end); }
            }
            return null;
        }
        return null;
    }

    // Rows `start` to `end`, each as drawn, its ends trimmed, a line break where each row ends.
    static string Joined(IReadOnlyList<string> rows, int start, int end) =>
        string.Join('\n', rows.Skip(start).Take(end - start + 1).Select(r => r.Trim(' ')));

    // The hint a part of the hints reads as, each row break in it a space or nothing; null when
    // it is none.
    static string? Hint(string part)
    {
        var bits = part.Trim(' ', '\n').Split('\n');
        if (bits.Length > 4 || bits.Any(b => b.Length == 0)) { return null; }
        for (var breaks = 0; breaks < 1 << (bits.Length - 1); breaks++)
        {
            var text = bits[0];
            for (var i = 1; i < bits.Length; i++) { text += (((breaks >> (i - 1)) & 1) == 1 ? " " : "") + bits[i]; }
            if (HintItems.Contains(text)) { return text; }
        }
        return null;
    }

    // The question as the form may draw it, line by line, each line as `line` reads it, blank
    // lines left out (Drawn skips the blank rows between lines).
    static string Lines(string? text, Func<string, string> line) =>
        string.Join('\n', (text ?? "").Split('\n', '\r').Select(line).Where(l => l.Trim(' ').Length > 0));

    // The question as written, each line's own indent and spaces kept (its trailing spaces are
    // not drawn), for a CLI that draws them so; null when it holds white space of another kind,
    // which the host does not know how the CLI draws.
    static string? AsWritten(string? text) =>
        (text ?? "").Any(c => char.IsWhiteSpace(c) && c is not (' ' or '\n' or '\r')) ? null : Lines(text, l => l.TrimEnd(' '));

    // Whether the rows from `at` read as `text` (Lines), each line wrapped onto as many rows as
    // it takes, rows of `width` columns; `at` is left after its last row, or at the row that
    // does not read so. Every row is read as drawn, from the question's column (where its first
    // row starts, less that line's own indent): it must be the text's next characters exactly,
    // its spaces as they are. Between two rows of a line, the space the row broke at may be
    // left out or drawn at the next row's start; where there is none, the break must be one
    // line breaking allows (Breaks), and the next row starts at the question's column, so
    // "ag-" over " test-ops" (a space after the hyphen the CLI would not draw there) is not
    // "ag-test-ops". Blank rows are taken only between lines. With `anchor`, the column is that
    // one, never inferred from the text's own indent.
    static bool Drawn(IReadOnlyList<string> rows, ref int at, string text, int width, int anchor = -1)
    {
        var (p, column, spaced) = (0, anchor, false);
        while (true)
        {
            if (at >= rows.Count) { return false; }
            var row = rows[at].TrimEnd(' ');
            if (column < 0)
            {
                var own = 0;
                while (own < text.Length && text[own] == ' ') { own++; }
                column = Indent(row) - own;
            }
            if (column < 0 || Indent(row) < column) { return false; }
            var drawn = row[column..];
            if (spaced && !drawn.StartsWith(' ')) { p++; }
            if (drawn.Length == 0 || drawn.Length > text.Length - p || string.CompareOrdinal(text, p, drawn, 0, drawn.Length) != 0) { return false; }
            (p, at, spaced) = (p + drawn.Length, at + 1, false);
            if (p == text.Length) { return true; }
            if (text[p] == '\n') { (p, at) = (p + 1, Next(rows, at)); }
            else if (text[p] == ' ') { spaced = true; }
            else if (!Breaks(text, p, width)) { return false; }
        }
    }

    // Whether a row may break before `text[p]` with no space there: after a hyphen, a dash or a
    // slash, beside a wide character (CJK, an emoji), or inside a word longer than a row.
    static bool Breaks(string text, int p, int width)
    {
        if (text[p - 1] is '-' or '/' or '\u2010' or '\u2013' or '\u2014' || Wide(text[p - 1]) || Wide(text[p])) { return true; }
        var (start, end) = (p, p);
        while (start > 0 && text[start - 1] is not (' ' or '\n')) { start--; }
        while (end < text.Length && text[end] is not (' ' or '\n')) { end++; }
        return end - start > width;
    }

    static bool Wide(char c) =>
        char.IsSurrogate(c) || c is >= '\u1100' and <= '\u115F' or >= '\u2E80' and <= '\uA4CF' or >= '\uAC00' and <= '\uD7A3'
            or >= '\uF900' and <= '\uFAFF' or >= '\uFE30' and <= '\uFE4F' or >= '\uFF00' and <= '\uFF60' or >= '\uFFE0' and <= '\uFFE6';

    static int Next(IReadOnlyList<string> rows, int from)
    {
        while (from < rows.Count && rows[from].Trim().Length == 0) { from++; }
        return from;
    }

    static string Collapse(string text) => Spaces().Replace(text, " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    // An empty Other box, as Copilot CLI 1.0.105 draws it (`Dxn`, and the other lists' `jl` with
    // `placeholder:"Type your answer..."`): the caret, then the placeholder, whole or cut short
    // with an ellipsis where the row is too narrow; the caret alone in its place. A text or number
    // box (`Fxn`, `Lxn`) draws no placeholder.
    const string OtherPlaceholder = "Type your answer...";

    static string Unplaceheld(string row)
    {
        if (CaretRow().Match(row) is not { Success: true } m) { return row; }
        var text = m.Groups[2].Value;
        var shown = text == OtherPlaceholder || text.Length > 1 && text[^1] == '\u2026' && OtherPlaceholder.StartsWith(text[..^1], StringComparison.Ordinal);
        return shown ? m.Groups[1].Value : row;
    }

    [GeneratedRegex(@"^(\s*\u276F\s*)(.*?)\s*$")]
    private static partial Regex CaretRow();

    // "1. Yes", highlighted or not, bare or between a box's sides.
    [GeneratedRegex(@"^[\s\u2502\u2503|]*(?:\u276F\s*)?1\.\s+Yes\b")]
    private static partial Regex PermissionRow();
}
