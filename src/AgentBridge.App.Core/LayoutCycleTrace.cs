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

    readonly Queue<string> lines = [];
    int dropped;

    public int Count { get { lock (lines) { return lines.Count; } } }

    // True when the line is this process's layout cycle trace and was kept.
    public bool Add(int fromProcess, string line)
    {
        if (fromProcess != processId) { return false; }
        line = line.TrimEnd('\r', '\n');
        if (!line.StartsWith(Prefix, StringComparison.Ordinal)) { return false; }
        lock (lines)
        {
            lines.Enqueue(line);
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

    public readonly record struct Batch(string[] Lines, int Dropped);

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
        var kept = batch.Lines;
        var older = batch.Dropped;
        if (kept.Length == 0) { return []; }

        var markers = 0;
        var seen = new Dictionary<string, Element>();
        var order = new List<Element>();
        foreach (var line in kept)
        {
            var fields = Field().Matches(line).Select(m => m.Groups[1].Value).ToArray();
            var type = Value(fields, "ClassName: ");
            if (type is null) { markers++; continue; }
            var name = Value(fields, "Name: ");
            var instance = Value(fields, "Instance: ") ?? "";
            var key = $"{type}|{name}|{instance}";
            if (!seen.TryGetValue(key, out var element))
            {
                element = new(type, string.IsNullOrEmpty(name) ? "(unnamed)" : name, instance);
                seen[key] = element;
                order.Add(element);
            }
            element.Lines++;
            if (int.TryParse(Value(fields, "LayoutCycleCountdown: "), out var countdown))
            {
                element.High = Math.Max(element.High, countdown);
                element.Low = Math.Min(element.Low, countdown);
            }
            foreach (var field in fields)
            {
                if (field.StartsWith("LayoutCycleCountdown: ", StringComparison.Ordinal) || field.StartsWith("ClassName: ", StringComparison.Ordinal)
                    || field.StartsWith("Name: ", StringComparison.Ordinal) || field.StartsWith("Instance: ", StringComparison.Ordinal)
                    || field.StartsWith("TypeIndex: ", StringComparison.Ordinal) || field.Length == 0) { continue; }
                var message = Bound(field, MaxMessage);
                if (element.Messages.Count < MessagesShown && !element.Messages.Contains(message)) { element.Messages.Add(message); }
            }
        }

        var summary = new List<string>
        {
            $"layout cycle trace: {kept.Length} lines{(older > 0 ? $" ({older} older dropped)" : "")}, {markers} iteration markers, {order.Count} elements (#7529)",
        };
        foreach (var e in order.OrderByDescending(e => e.Lines).Take(elements))
        {
            var range = e.High >= 0 ? $", countdown {e.High}..{e.Low}" : "";
            var messages = e.Messages.Count > 0 ? "; " + string.Join(" | ", e.Messages) : "";
            summary.Add(Bound($"  element {e.Type} '{e.Name}' {e.Instance}: {e.Lines} lines{range}{messages}", MaxLine + 16));
        }
        foreach (var line in kept.Skip(Math.Max(0, kept.Length - rawLines)))
        {
            summary.Add("  trace " + Bound(line[Prefix.Length..].Trim(), MaxLine));
        }
        return summary;
    }

    static string? Value(string[] fields, string label) =>
        fields.FirstOrDefault(f => f.StartsWith(label, StringComparison.Ordinal)) is { } field ? field[label.Length..] : null;

    static string Bound(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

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
