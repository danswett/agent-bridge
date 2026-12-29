namespace AgentBridge.App.Core;

public enum CycleRelayoutStep { Relayout, Skip, Stopped }

// When a layout cycle asks for the whole window to be measured and arranged again (#7529). A cycle abandons its layout
// pass, so one relayout lets a window resized in it draw again; at most Limit a run. A relayout followed within Echo by
// another cycle may not have settled the layout and may have fed the UI exception guard (3 in 10 s) a fresh pass to fail
// in, so relayouts hold for Cooldown, and Cycled says so once per hold (Stopped) for one log line. Elapsed time is no
// proof that the relayout caused that cycle, so a hold is never for the run: after Cooldown, a cycle gets a relayout
// again, still within Limit. UI thread only.
public sealed class CycleRelayout(TimeProvider? time = null)
{
    public const int Limit = 3;
    public static readonly TimeSpan Echo = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(30);

    readonly TimeProvider clock = time ?? TimeProvider.System;
    bool queued;
    long? relaidAt, heldAt;

    public int Count { get; private set; }
    public bool Stopped => heldAt is { } at && clock.GetElapsedTime(at) < Cooldown;

    public CycleRelayoutStep Cycled()
    {
        if (Stopped || queued) { return CycleRelayoutStep.Skip; }
        if (relaidAt is { } at && clock.GetElapsedTime(at) < Echo)
        {
            relaidAt = null;
            heldAt = clock.GetTimestamp();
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