using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Delivery.Copilot;

namespace AgentBridge.Host.Delivery.Codex;

// #7947: Codex's blocking question (request_user_input, offered in Plan mode), as codex-cli 0.172.0 draws it and writes it
// to its rollout. Captured live, Dec 16 (a throwaway session, 120x45):
//
//     Question 1/1 (1 unanswered)
//     Which size should the banner be?
//
//     › 1. Small              compact
//       2. Large              roomy
//       3. None of the above  Optionally, add details in notes (tab)
//
//     tab to add notes | enter to submit answer | esc to interrupt
//
// Two things seen at the keyboard decide how it may be typed into, and both forbid typing blind:
//   a digit selects that option AND submits at once, with no Enter, so nothing but arrows and Enter is ever sent here;
//   the list wraps (Up from the first row lands on the last), so no number of Ups reaches a known row, and the walk is
//   counted from the row that is marked on the screen as read, and held to that screen.

// One question of a call: the id Codex records its answer under, its text, and its options' labels in order.
public sealed record CodexAsk(string Id, string Text, IReadOnlyList<string> Options);

public static class CodexQuestionForm
{
    public const string None = "None of the above";

    // The call's one question, or why it is not answered from here. Several questions in one call were not captured
    // ("Question 1/2": how the list moves on between them is not known), so they are answered at the machine.
    public static (CodexAsk? Ask, string? Problem) Read(JsonElement arguments)
    {
        const string unread = "this Codex question could not be read as one list of options; answer at the machine";
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty("questions", out var list) || list.ValueKind != JsonValueKind.Array) { return (null, unread); }
        if (list.GetArrayLength() == 0) { return (null, unread); }
        if (list.GetArrayLength() != 1) { return (null, "Codex asked several questions at once, which the host does not answer yet; answer at the machine"); }
        var q = list[0];
        if (q.ValueKind != JsonValueKind.Object || Str(q, "id") is not { Length: > 0 } id || Str(q, "question") is not { Length: > 0 } text
            || !q.TryGetProperty("options", out var opts) || opts.ValueKind != JsonValueKind.Array) { return (null, unread); }
        var options = new List<string>();
        foreach (var o in opts.EnumerateArray())
        {
            var label = o.ValueKind == JsonValueKind.String ? o.GetString() : o.ValueKind == JsonValueKind.Object ? Str(o, "label") : null;
            // A label Codex's own last row would be mistaken for, or one given twice, cannot be told apart on screen.
            if (string.IsNullOrWhiteSpace(label) || label == None || options.Contains(label)) { return (null, unread); }
            options.Add(label);
        }
        return options.Count == 0 ? (null, unread) : (new CodexAsk(id, text, options), null);
    }

    internal static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

// The prompt as the screen shows it: its rows from the "Question 1/1" line to the footer exactly as read, which of the
// list's rows is marked (0 is the first option; the last is Codex's own "None of the above"), and where the list and the
// footer are.
public sealed record CodexQuestionScreen(IReadOnlyList<ScreenRow> Rows, int FirstOption, int Count, int Marked, int Footer)
{
    internal const string Footer0 = "tab to add notes | enter to submit answer | esc to interrupt";
    const string Mark = "  › ";
    const string Unmarked = "    ";

    // Found only when it reads as captured: the counter line, the question's own text on one row, a blank row, each option
    // in order on a row of its own ("n. label", then its description if it has one), "None of the above" after the last, a
    // blank row, the footer, and nothing under it. Exactly one row is marked. Anything else (a wrapped question or option,
    // an open notes row, a list with no row marked, another prompt) is not this prompt as the host knows it.
    public static (CodexQuestionScreen? Screen, string? Problem) Read(IReadOnlyList<string> rows, CodexAsk ask)
    {
        const string unseen = "Codex's question could not be found on its screen as the host knows it; answer at the machine";
        var question = -1;
        for (var i = rows.Count - 1; i >= 1 && question < 0; i--) { if (rows[i].Trim(' ') == ask.Text) { question = i; } }
        if (question < 1 || rows[question - 1].Trim(' ') != "Question 1/1 (1 unanswered)") { return (null, unseen); }
        var first = question + 2;
        var count = ask.Options.Count + 1;
        if (first + count + 1 >= rows.Count || rows[question + 1].Trim(' ').Length != 0) { return (null, unseen); }
        var marked = -1;
        for (var n = 0; n < count; n++)
        {
            var row = rows[first + n].TrimEnd(' ');
            var named = (n + 1).ToString(CultureInfo.InvariantCulture) + ". " + (n < ask.Options.Count ? ask.Options[n] : CodexQuestionForm.None);
            var selected = row.StartsWith(Mark, StringComparison.Ordinal);
            if (!selected && !row.StartsWith(Unmarked, StringComparison.Ordinal)) { return (null, unseen); }
            var rest = row[Mark.Length..];
            // The label whole: followed by nothing, or by the gap before its description (two spaces or more).
            if (!rest.StartsWith(named, StringComparison.Ordinal) || (rest.Length > named.Length && !rest[named.Length..].StartsWith("  ", StringComparison.Ordinal))) { return (null, unseen); }
            if (selected) { if (marked >= 0) { return (null, unseen); } marked = n; }
        }
        var footer = first + count + 1;
        if (marked < 0 || rows[footer - 1].Trim(' ').Length != 0 || rows[footer].Trim(' ') != Footer0
            || rows.Skip(footer + 1).Any(r => r.Trim(' ').Length != 0)) { return (null, unseen); }
        return (new([.. Enumerable.Range(question - 1, footer - question + 2).Select(i => new ScreenRow(i, rows[i].TrimEnd(' ')))], first, count, marked, footer), null);
    }

    // The prompt recognised with nothing known of the call (a code-mode call, whose arguments are JavaScript source the host
    // never reads): the counter line, one row of question, a blank, rows numbered from 1 with the last "None of the above",
    // a blank, and either of the prompt's footers. Enough to say a person is being asked and what; never enough to type on.
    public static (string Text, IReadOnlyList<string> Labels)? Seen(IReadOnlyList<string> rows)
    {
        var counter = -1;
        for (var i = rows.Count - 1; i >= 0 && counter < 0; i--) { if (rows[i].Trim(' ') == "Question 1/1 (1 unanswered)") { counter = i; } }
        if (counter < 0 || counter + 3 >= rows.Count || rows[counter + 1].Trim(' ') is not { Length: > 0 } text || rows[counter + 2].Trim(' ').Length != 0) { return null; }
        var labels = new List<string>();
        var at = counter + 3;
        for (; at < rows.Count; at++)
        {
            var row = rows[at].TrimEnd(' ');
            if (!row.StartsWith(Mark, StringComparison.Ordinal) && !row.StartsWith(Unmarked, StringComparison.Ordinal)) { break; }
            var number = (labels.Count + 1).ToString(CultureInfo.InvariantCulture) + ". ";
            if (!row.AsSpan(Mark.Length).StartsWith(number, StringComparison.Ordinal)) { break; }
            var rest = row[(Mark.Length + number.Length)..];
            var gap = rest.IndexOf("  ", StringComparison.Ordinal);
            labels.Add(gap < 0 ? rest : rest[..gap]);
        }
        if (labels.Count < 2 || labels[^1] != CodexQuestionForm.None || at + 1 >= rows.Count || rows[at].Trim(' ').Length != 0) { return null; }
        var footer = rows[at + 1].Trim(' ');
        if (footer != Footer0 && footer != "tab or esc to clear notes | enter to submit answer") { return null; }
        return (text, [.. labels.Take(labels.Count - 1)]);
    }

    // The same rows with the mark on another row of the list: what the screen must read once the walk has landed there.
    internal IReadOnlyList<ScreenRow> With(int marked) =>
        [.. Rows.Select(r => r.Row < FirstOption || r.Row >= FirstOption + Count ? r
            : new ScreenRow(r.Row, (r.Row - FirstOption == marked ? Mark : Unmarked) + r.Text[Mark.Length..]))];

    internal IReadOnlyList<ScreenRowCheck> Below => [new(Footer + 1, ScreenCheck.BlankFrom, [])];
}

public sealed record CodexQuestionPlan(KeyPlan Keys, string Id, IReadOnlyList<string> Expected);

public static class CodexQuestionPlanner
{
    public const int MoveMs = 240;
    public const int EnterDelayMs = 120;

    // The keys for one of the question's own options. Down, and only Down, from the row marked on the screen as read to
    // the chosen one (the list wraps, so that is always some number of Downs under its length), held to that screen; then
    // Enter alone, held to the same screen with the mark on the chosen row and nothing else changed. Never a digit: one
    // selects its row and submits at once. A send whose rows do not hold types nothing.
    public static (CodexQuestionPlan? Plan, string? Problem) Option(CodexAsk ask, CodexQuestionScreen screen, string label)
    {
        var target = -1;
        for (var i = 0; i < ask.Options.Count; i++) { if (ask.Options[i] == label) { target = i; } }
        if (target < 0) { return (null, $"\"{ask.Id}\": \"{label}\" is not one of the question's options"); }
        var downs = (target - screen.Marked + screen.Count) % screen.Count;
        var sends = new List<KeySend>();
        if (downs > 0) { sends.Add(new(string.Concat(Enumerable.Repeat(KeyPlan.Down, downs)), false, 0, MoveMs, screen.Rows, screen.Below)); }
        sends.Add(new("", true, EnterDelayMs, 0, screen.With(target), screen.Below));
        return (new(new KeyPlan(sends), ask.Id, [label]), null);
    }
}

// What a Codex rollout says about one request_user_input call, by its call id: its arguments, the answers its
// function_call_output recorded (question id to what was answered), and whether the turn ended or was interrupted after it.
public sealed record CodexCallState(JsonElement? Arguments, IReadOnlyDictionary<string, IReadOnlyList<string>>? Answers, bool Ended, long ScannedTo, bool Readable = true);

public static class CodexQuestionRollout
{
    static readonly long[] Windows = [4L << 20, 64L << 20, long.MaxValue];
    public const string Tool = "request_user_input";

    public static CodexCallState Find(string path, string callId)
    {
        var length = Jsonl.Length(path);
        CodexCallState? state = null;
        foreach (var window in Windows)
        {
            var from = window >= length ? 0 : length - window;
            state = Scan(path, callId, from, requireStart: true);
            if (state.Arguments is not null || from == 0) { break; }
        }
        return state!;
    }

    public static CodexCallState Since(string path, string callId, long from) => Scan(path, callId, from, requireStart: false);

    // The id of a code-mode call (custom_tool_call "exec") the rollout's last megabyte shows begun and not yet returned, in
    // a turn not over: the only state in which Codex can be asking through it. Its input is never read. Null otherwise,
    // and when the rollout cannot be read.
    public static string? PendingCode(string path)
    {
        var length = Jsonl.Length(path);
        string? pending = null;
        return Jsonl.Lines(path, Math.Max(0, length - (1L << 20)), skipFirst: length > 1L << 20, Line) is null ? null : pending;

        void Line(ReadOnlySpan<byte> bytes, long start)
        {
            var call = bytes.IndexOf("\"custom_tool_call"u8) >= 0;
            if (!call && bytes.IndexOf("\"turn_aborted\""u8) < 0 && bytes.IndexOf("\"task_complete\""u8) < 0 && bytes.IndexOf("\"task_started\""u8) < 0) { return; }
            JsonDocument doc;
            try { doc = JsonDocument.Parse(bytes.ToArray()); }
            catch (JsonException) { return; }
            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) { return; }
                switch (CodexQuestionForm.Str(p, "type"))
                {
                    case "custom_tool_call" when CodexQuestionForm.Str(p, "name") == "exec": pending = CodexQuestionForm.Str(p, "call_id"); break;
                    case "custom_tool_call_output" when CodexQuestionForm.Str(p, "call_id") == pending: pending = null; break;
                    case "turn_aborted" or "task_complete" or "task_started": pending = null; break;
                }
            }
        }
    }

    static CodexCallState Scan(string path, string callId, long from, bool requireStart)
    {
        var id = Encoding.UTF8.GetBytes($"\"{callId}\"");
        JsonElement? arguments = null;
        Dictionary<string, IReadOnlyList<string>>? answers = null;
        var (started, ended) = (!requireStart, false);
        if (Jsonl.Lines(path, from, skipFirst: requireStart, Line) is not { } scannedTo) { return new(null, null, false, from, Readable: false); }
        return new(arguments, started ? answers : null, started && ended, scannedTo);

        void Line(ReadOnlySpan<byte> bytes, long start)
        {
            var named = bytes.IndexOf(id) >= 0;
            // The turn over, by the person's Esc or by its own end: the prompt is gone with it.
            var over = !named && (bytes.IndexOf("\"turn_aborted\""u8) >= 0 || bytes.IndexOf("\"task_complete\""u8) >= 0);
            if (!named && !over) { return; }
            JsonDocument doc;
            try { doc = JsonDocument.Parse(bytes.ToArray()); }
            catch (JsonException) { return; }
            using (doc)
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) { return; }
                var type = CodexQuestionForm.Str(p, "type");
                if (over) { if (started && type is "turn_aborted" or "task_complete") { ended = true; } return; }
                if (CodexQuestionForm.Str(p, "call_id") != callId) { return; }
                if (type == "function_call" && arguments is null && CodexQuestionForm.Str(p, "name") == Tool)
                {
                    arguments = Parsed(p, "arguments") ?? default(JsonElement);
                    started = true;
                }
                else if (type == "function_call_output" && started && answers is null) { answers = Recorded(Parsed(p, "output")); }
            }
        }
    }

    // A member Codex writes as a JSON string (a call's arguments, its output), or already as an object.
    static JsonElement? Parsed(JsonElement payload, string name)
    {
        if (!payload.TryGetProperty(name, out var v)) { return null; }
        if (v.ValueKind == JsonValueKind.Object) { return v.Clone(); }
        if (v.ValueKind != JsonValueKind.String) { return null; }
        try { using var doc = JsonDocument.Parse(v.GetString()!); return doc.RootElement.Clone(); }
        catch (JsonException) { return null; }
    }

    // { "answers": { "<question id>": { "answers": [ "<label>", "user_note: <words>"? ] } } }. An output that is not that
    // (the call failed, or was cancelled) records nothing for any question: an empty map, which matches no answer.
    static Dictionary<string, IReadOnlyList<string>> Recorded(JsonElement? output)
    {
        var recorded = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (output is not { ValueKind: JsonValueKind.Object } o || !o.TryGetProperty("answers", out var all) || all.ValueKind != JsonValueKind.Object) { return recorded; }
        foreach (var q in all.EnumerateObject())
        {
            if (q.Value.ValueKind != JsonValueKind.Object || !q.Value.TryGetProperty("answers", out var given) || given.ValueKind != JsonValueKind.Array) { continue; }
            recorded[q.Name] = [.. given.EnumerateArray().Select(a => a.ValueKind == JsonValueKind.String ? a.GetString() ?? "" : a.GetRawText())];
        }
        return recorded;
    }
}

public static class CodexQuestionVerifier
{
    // Delivered only when Codex recorded, for this question's id, exactly what was answered: the same entries in order.
    public static (bool Matched, string? Reason) Check(CodexQuestionPlan plan, IReadOnlyDictionary<string, IReadOnlyList<string>> answers) =>
        answers.TryGetValue(plan.Id, out var recorded) && recorded.SequenceEqual(plan.Expected, StringComparer.Ordinal)
            ? (true, null)
            : (false, "Codex recorded a different answer than the one sent; check it at the machine");
}
