using System.Globalization;

namespace AgentBridge.Inbox.Adapters.Copilot;

// FABLE-KEEPER-TURN-NEVER-ENDS item 3: the last few things said over ACP, so the keeper's log can show what happened when a turn's answer
// was an error, unreadable or never came. Bounded in lines and in line length, and a run of the same line (a streamed reply's chunks) is one
// line with its count. Frames are traced by shape only (direction, method, id, update kind, stop reason, error code), never their params or
// text: a method, update kind or stop reason shows only when it is a value AcpClient knows (else "other"), and a string id only its
// length. The runtime's stderr is kept by shape alone. Every line is still made one line and cut short here, as a backstop.
public sealed class AcpTrace(int capacity = AcpTrace.Capacity)
{
    public const int Capacity = 40, Width = 200;
    readonly List<(long Seq, string At, string Text, int Count)> lines = [];
    long seq;

    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;

    public void Add(string line)
    {
        var plain = new string([.. line.Select(c => char.IsControl(c) ? ' ' : c)]);
        var text = plain.Length <= Width ? plain : plain[..Width];
        var at = Clock().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        lock (lines)
        {
            // A repeat moves to the end under a new Seq, so a reader that already took the run sees its new count.
            if (lines.Count > 0 && lines[^1].Text == text) { lines[^1] = (++seq, at, text, lines[^1].Count + 1); return; }
            lines.Add((++seq, at, text, 1));
            if (lines.Count > capacity) { lines.RemoveAt(0); }
        }
    }

    // The lines kept after `after` (a Seq this returned before, or 0), oldest first.
    public IReadOnlyList<(long Seq, string Line)> Since(long after)
    {
        lock (lines) { return [.. lines.Where(l => l.Seq > after).Select(l => (l.Seq, $"{l.At} {l.Text}" + (l.Count > 1 ? $" (x{l.Count})" : "")))]; }
    }
}
