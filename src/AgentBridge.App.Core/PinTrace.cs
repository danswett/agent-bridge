namespace AgentBridge.App.Core;

// #1756: the transcript's end pin left no trace in app.log, so a report of the view leaving the bottom, or bouncing
// there, could only be reasoned about, never read back from the session it happened in. What is written is the code
// path and the numbers (offset, extent, viewport), never what the transcript holds. Bounded: a wheel spun at the end
// or a storm of corrections must not fill the log, so no more than Budget lines, the held-back count among them, are
// written in any rolling Window; the lines held back are counted in one line once the budget has room again.
public sealed class PinTrace(TimeProvider? time = null)
{
    public const int Budget = 12;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    readonly TimeProvider clock = time ?? TimeProvider.System;
    // Monotonic stamps of every line written in the last Window: a wall-clock step must not free or hold the budget.
    readonly Queue<long> stamps = new();
    int held;

    // The lines to write for this event, in order: none while the rolling budget is spent.
    public IReadOnlyList<string> Lines(string line)
    {
        while (stamps.Count > 0 && clock.GetElapsedTime(stamps.Peek()) >= Window) { stamps.Dequeue(); }
        var lines = new List<string>(2);
        if (held > 0 && stamps.Count < Budget)
        {
            lines.Add($"transcript pin: {held} more lines were held back");
            stamps.Enqueue(clock.GetTimestamp());
            held = 0;
        }
        if (stamps.Count < Budget) { lines.Add("transcript pin: " + line); stamps.Enqueue(clock.GetTimestamp()); }
        else { held++; }
        return lines;
    }
}