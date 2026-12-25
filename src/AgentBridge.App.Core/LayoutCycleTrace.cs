using System.Text.RegularExpressions;

namespace AgentBridge.App.Core;

// DIAGNOSTIC (#7529): HOME's layout cycles name no element; the app log only shows where focus was. With
// DebugSettings.LayoutCycleTracingLevel set, WinUI writes "[LayoutCycleTracing] ..." debug output for the last passes
// before a cycle, naming each element whose size or layout property changed. This keeps that output for this process
// and sums it up for app.log: the elements that recur most (the oscillating ones) and the newest raw lines.
public sealed partial class LayoutCycleTrace(int processId, int capacity = 4000)
{
    public const string Prefix = "[LayoutCycleTracing]";
    public const int MaxLine = 300;
    const int MaxMessage = 80;
    const int MessagesShown = 6;

    // A conversation correction's own UpdateLayout caught a cycle (SessionView.EndPin): the app arms the capture then too.
    public static Action? CorrectionCycled { get; set; }

    readonly Queue<Kept> lines = [];
    int dropped;

    public int Count { get { lock (lines) { return lines.Count; } } }

    // True when the line is this process's layout cycle trace and was kept. It is kept as its projection onto the shapes
    // WinUI's tracer writes, never as the raw text: that is all app.log, and so feedback, can ever see of it.
    public bool Add(int fromProcess, string line)
    {
        if (fromProcess != processId) { return false; }
        line = line.TrimEnd('\r', '\n');
        if (!line.StartsWith(Prefix, StringComparison.Ordinal)) { return false; }
        var kept = Project(line[Prefix.Length..].Trim());
        lock (lines)
        {
            lines.Enqueue(kept);
            if (lines.Count > capacity) { lines.Dequeue(); dropped++; }
        }
        return true;
    }

    // The summary for app.log, one entry a line; empty when nothing was traced. Clears what it read.
    public IReadOnlyList<string> Drain(int rawLines = RawLines, int elements = Elements) => Summarize(Take(), rawLines, elements);

    public const int RawLines = 120;
    public const int Elements = 10;
    // The most lines a summary has: its header, the elements, and the newest raw lines.
    public const int MaxSummaryLines = 1 + Elements + RawLines;
    // AppLog keeps only the last 40 lines of a single entry.
    public const int LinesPerEntry = 40;

    // Opaque outside Core: it carries the redacted projections, which only Summarize may turn into text. The app holds
    // one across threads (LayoutCycleCapture) but can neither read nor build its lines.
    public readonly struct Batch
    {
        internal Batch(Kept[] lines, int dropped) { Lines = lines; Dropped = dropped; }
        internal Kept[] Lines { get; }
        internal int Dropped { get; }
    }

    // The cheap part, for the UI thread: copies at most capacity lines out under the lock and clears them. No parsing.
    public Batch Take()
    {
        lock (lines)
        {
            var batch = new Batch([.. lines], dropped);
            lines.Clear();
            dropped = 0;
            return batch;
        }
    }

    // The summary's lines grouped into app.log entries, so a flush is a few writes, not one a line.
    public static IReadOnlyList<string> Entries(IReadOnlyList<string> summary, int perEntry = LinesPerEntry) =>
        [.. summary.Chunk(perEntry).Select(chunk => string.Join("\n", chunk))];

    // The parse, for a pool thread.
    public static IReadOnlyList<string> Summarize(Batch batch, int rawLines = RawLines, int elements = Elements)
    {
        var kept = batch.Lines ?? [];
        var older = batch.Dropped;
        if (kept.Length == 0) { return []; }

        var markers = 0;
        var withheld = 0;
        var seen = new Dictionary<string, Element>();
        var order = new List<Element>();
        foreach (var line in kept)
        {
            withheld += line.Withheld;
            if (line.Marker) { markers++; continue; }
            if (line.Type is null) { continue; }
            var key = $"{line.Type}|{line.Name}|{line.Instance}";
            if (!seen.TryGetValue(key, out var element))
            {
                element = new(line.Type, line.Name!, line.Instance!);
                seen[key] = element;
                order.Add(element);
            }
            element.Lines++;
            if (line.Countdown >= 0)
            {
                element.High = Math.Max(element.High, line.Countdown);
                element.Low = Math.Min(element.Low, line.Countdown);
            }
            foreach (var message in line.Messages ?? [])
            {
                if (element.Messages.Count < MessagesShown && !element.Messages.Contains(message)) { element.Messages.Add(message); }
            }
        }

        var summary = new List<string>
        {
            $"layout cycle trace: {kept.Length} lines{(older > 0 ? $" ({older} older dropped)" : "")}, {markers} iteration markers, {order.Count} elements"
                + $"{(withheld > 0 ? $", {withheld} withheld" : "")} (#7529)",
        };
        foreach (var e in order.OrderByDescending(e => e.Lines).Take(elements))
        {
            var range = e.High >= 0 ? $", countdown {e.High}..{e.Low}" : "";
            var messages = e.Messages.Count > 0 ? "; " + string.Join(" | ", e.Messages) : "";
            summary.Add(Bound($"  element {e.Type} '{e.Name}' {e.Instance}: {e.Lines} lines{range}{messages}", MaxLine + 16));
        }
        foreach (var line in kept.Skip(Math.Max(0, kept.Length - rawLines)))
        {
            summary.Add("  trace " + Bound(line.Text, MaxLine));
        }
        return summary;
    }

    // Each field must have a shape the tracer writes (LayoutManager.cpp, errorcontext.cpp, uielement.cpp, framework.cpp
    // and depends.cpp in microsoft-ui-xaml): a countdown, a class name, an x:Name, an instance pointer, a type index or
    // a layout message with numbers only. Anything else is withheld and only counted.
    static Kept Project(string body)
    {
        if (body.Length > MaxInput) { return Kept.Unknown; }
        if (Marker().IsMatch(body)) { return new Kept(body, Marker: true); }
        if (!Fields().IsMatch(body)) { return Kept.Unknown; }

        string? type = null, name = null, instance = null, typeIndex = null;
        var countdown = -1;
        var withheld = 0;
        var messages = new List<string>();
        foreach (var field in Field().Matches(body).Select(m => m.Groups[1].Value))
        {
            if (field.Length == 0) { continue; }
            if (Labelled(field, "LayoutCycleCountdown: ") is { } c) { if (!int.TryParse(c, out countdown)) { countdown = -1; withheld++; } }
            else if (Labelled(field, "ClassName: ") is { } t) { type = ClassName().IsMatch(t) ? t : Withhold("(type withheld)", ref withheld); }
            else if (Labelled(field, "Name: ") is { } n) { name = n.Length == 0 ? null : Identifier().IsMatch(n) ? n : Withhold("(name withheld)", ref withheld); }
            else if (Labelled(field, "Instance: ") is { } i) { instance = Pointer().IsMatch(i) ? i : Withhold("(instance withheld)", ref withheld); }
            else if (Labelled(field, "TypeIndex: ") is { } x) { typeIndex = int.TryParse(x, out _) ? x : Withhold(null, ref withheld); }
            else if (Message().IsMatch(field)) { messages.Add(Bound(field, MaxMessage)); }
            else { withheld++; }
        }
        type ??= typeIndex is null ? "(type unknown)" : $"(type index {typeIndex})";
        name ??= "(unnamed)";
        instance ??= "";
        var text = $"{type} '{name}' {instance}{(countdown >= 0 ? $" countdown {countdown}" : "")}: {string.Join(" | ", messages)}"
            + (withheld > 0 ? $" ({withheld} withheld)" : "");
        return new Kept(text, Type: type, Name: name, Instance: instance, Countdown: countdown, Messages: [.. messages], Withheld: withheld);
    }

    static string? Labelled(string field, string label) => field.StartsWith(label, StringComparison.Ordinal) ? field[label.Length..] : null;

    static string? Withhold(string? placeholder, ref int withheld)
    {
        withheld++;
        return placeholder;
    }

    static string Bound(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    const int MaxInput = 1024;
    const string Number = @"[-+]?(?:\d+(?:\.\d+)?(?:[eE][-+]?\d+)?|inf|nan(?:\(ind\))?)";
    const string Size = Number + " ?x ?" + Number;

    [GeneratedRegex(@"^Layout Iteration Countdown: \d{1,9}\.(?: (?:Launching (?:Measure|Arrange|EffectiveViewport) Pass|Raising (?:SizeChanged|LayoutUpdated) Events)\.)?$")]
    private static partial Regex Marker();

    [GeneratedRegex("^\"[^\"]*\"(?:,\"[^\"]*\")*$")]
    private static partial Regex Fields();

    [GeneratedRegex("\"([^\"]*)\"")]
    private static partial Regex Field();

    // At most one flush per interval: cycles in between keep their lines (capacity bounds them) for the next flush.
    public sealed class Pace(TimeSpan every)
    {
        DateTimeOffset? last;

        public bool Due(DateTimeOffset now)
        {
            if (last is { } at && now - at < every) { return false; }
            last = now;
            return true;
        }
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_.`+]{0,159}$")]
    private static partial Regex ClassName();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
    private static partial Regex Identifier();

    [GeneratedRegex(@"^0x[0-9A-Fa-f]{1,16}$")]
    private static partial Regex Pointer();

    [GeneratedRegex(@"^(?:SetValue\((?:[A-Za-z_][A-Za-z0-9_.]{0,63}|\d{1,6})(?:=" + Number + "(?:," + Number + @"){0,3})?\)"
        + @"|Measure\(" + Size + @"\)|Arrange\(" + Number + ", ?" + Number + " " + Size + @"\)"
        + "|DesiredSize changed, old: " + Size + " new: " + Size + "|oldSize: " + Size + ")$")]
    private static partial Regex Message();

    internal sealed record Kept(string Text, bool Marker = false, string? Type = null, string? Name = null, string? Instance = null,
        int Countdown = -1, IReadOnlyList<string>? Messages = null, int Withheld = 0)
    {
        public static readonly Kept Unknown = new("(line withheld)", Withheld: 1);
    }

    sealed class Element(string type, string name, string instance)
    {
        public string Type { get; } = type;
        public string Name { get; } = name;
        public string Instance { get; } = instance;
        public int Lines { get; set; }
        public int High { get; set; } = -1;
        public int Low { get; set; } = int.MaxValue;
        public List<string> Messages { get; } = [];
    }
}