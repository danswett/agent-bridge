using AgentBridge.Local;

namespace AgentBridge.Host;

// What a person's update waits out (#8864): HeadlessLauncher's turns, or a test's.
interface ITurnWaiting
{
    (int Busy, DateTimeOffset Until)? TurnWaiting { get; }
    event Action? TurnWaitingChanged;
}

// #10469: host.status carries the turn wait (#10449), pushed to subscribers as it starts and as it ends.
static class HostTurnWait
{
    public static Func<UpdateTurnWait?> Reader(ITurnWaiting source) =>
        () => source.TurnWaiting is { } w ? new UpdateTurnWait(w.Busy, w.Until) : null;

    public static void Push(ITurnWaiting source, HostControl control) => source.TurnWaitingChanged += control.Refresh;
}
