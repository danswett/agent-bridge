namespace AgentBridge.App.Core;

// #1756: the transcript's end pin left no trace in app.log, so a report of the view leaving the bottom, or bouncing
// there, could only be reasoned about, never read back from the session it happened in. What is written is the code
// path and the numbers (offset, extent, viewport), never what the transcript holds. Bounded: a wheel spun at the end
// or a storm of corrections must not fill the log, so only Budget lines are let through in each Window, and the
// lines held back after that are counted in one line when the next window opens.
public sealed class PinTrace(TimeProvider? time = null)
{
    public const int Budget = 12;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    readonly TimeProvider clock = time ?? TimeProvider.System;
    // Monotonic: a wall-clock step must not reopen or hold shut the window.
    long opened;
    int written, held;
    bool begun;

    // The lines to write for this event, in order: none when the window's budget is spent.
    public IReadOnlyList<string> Lines(string line)
    {
        var lines = new List<string>(2);
        if (!begun || clock.GetElapsedTime(opened) >= Window)
        {
            if (held > 0) { lines.Add($"transcript pin: {held} more lines were held back in the last {Window.TotalMinutes:0} minutes"); }
            (opened, written, held, begun) = (clock.GetTimestamp(), 0, 0, true);
        }
        if (written < Budget) { written++; lines.Add("transcript pin: " + line); }
        else { held++; }
        return lines;
    }
}
