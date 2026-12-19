namespace AgentBridge.App.Core;

public enum CycleRelayoutStep { Relayout, Skip, Stopped }

// When a layout cycle asks for the whole window to be measured and arranged again (#7529). A cycle abandons its layout
// pass, so one relayout lets a window resized in it draw again; at most Limit a run. A relayout followed within Echo by
// another cycle did not settle the layout: it fed the UI exception guard a fresh pass to fail in, so relayouts stop for
// the run, and Cycled says so once (Stopped) for one log line. UI thread only.
public sealed class CycleRelayout(TimeProvider? time = null)
{
    public const int Limit = 3;
    public static readonly TimeSpan Echo = TimeSpan.FromSeconds(2);

    readonly TimeProvider clock = time ?? TimeProvider.System;
    bool queued;
    long? relaidAt;

    public int Count { get; private set; }
    public bool Stopped { get; private set; }

    public CycleRelayoutStep Cycled()
    {
        if (Stopped || queued) { return CycleRelayoutStep.Skip; }
        if (relaidAt is { } at && clock.GetElapsedTime(at) < Echo)
        {
            Stopped = true;
            return CycleRelayoutStep.Stopped;
        }
        if (Count >= Limit) { return CycleRelayoutStep.Skip; }
        queued = true;
        Count++;
        return CycleRelayoutStep.Relayout;
    }

    // The queued relayout ran: the window's measure and arrange were invalidated just now.
    public void Relaid()
    {
        queued = false;
        relaidAt = clock.GetTimestamp();
    }
}
