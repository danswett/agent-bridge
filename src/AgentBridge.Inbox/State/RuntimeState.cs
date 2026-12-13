using AgentBridge.Inbox.Contract;

namespace AgentBridge.Inbox.State;

public enum RuntimeActivity { Unknown, Idle, Busy, Ended }

// h: one runtime incarnation's activity (contract §6 state table, §8), folded from its own adapter's event log alone. INERT until r-t.
// The adapter records each change in order under one lock, so the fold through cursor N is that runtime's state when event N was
// recorded: Activity holds as of Cursor and claims nothing after it. The fold must start at the first event: a gap (a late
// subscriber or a trimmed log) leaves it unknown for good, as does a lost stream. Idle needs the transport negotiated and no turn
// open; ended needs keeper-observed process exit, which is final. A later incarnation needs a new instance.
public sealed class RuntimeState
{
    readonly Lock gate = new();
    bool up, lost, ended;
    string? open;

    public long Cursor { get; private set; }
    public RuntimeActivity Activity { get; private set; } = RuntimeActivity.Unknown;
    public string? Turn { get; private set; }

    public void Apply(RuntimeEvent e)
    {
        lock (gate)
        {
            if (ended || e.Cursor <= Cursor) { return; }
            if (e.Cursor != Cursor + 1) { lost = true; }
            Cursor = e.Cursor;
            if (e.Kind == "negotiated") { up = true; }
            else if (e.Kind == "ended") { ended = true; }
            else if (e.Kind == "unknown") { lost = true; }
            else if (e.Kind == "turn-start") { open = e.TurnId; }
            // Only the turn known to be running ends into idle; an end without its start proves nothing about what else runs.
            else if (e.Kind.StartsWith("turn-end:", StringComparison.Ordinal) && e.TurnId is not null && e.TurnId == open) { open = null; }
            (Activity, Turn) = ended ? (RuntimeActivity.Ended, null)
                : lost || !up ? (RuntimeActivity.Unknown, null)
                : open is { } turn ? (RuntimeActivity.Busy, turn) : (RuntimeActivity.Idle, (string?)null);
        }
    }
}
