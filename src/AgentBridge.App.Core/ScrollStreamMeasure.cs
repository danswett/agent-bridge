namespace AgentBridge.App.Core;

public sealed class ScrollStreamMeasure(double offset)
{
    double high = offset;
    (double Gap, double Extent)? last;
    double away;

    public int Frames { get; private set; }
    public int ShortFrames { get; private set; }
    public double WorstGap { get; private set; }
    public double WorstBack { get; private set; }
    // #1756: WorstBack is the offset's fall from its highest, and an extent that shrinks under a view at the end takes
    // the offset down with it. Main read 71.7 "moved back" while the view was never more than a line from the end, so
    // that number could not say whether anything moved on screen. This is how far the view got from the end beyond
    // what the end itself moved on: growth below a still view is not a retreat, nor is a fall the extent shared.
    public double WorstRetreat { get; private set; }

    public void Observe(double offset, double extent)
    {
        var gap = extent - offset;
        Frames++;
        if (gap > 0.5) { ShortFrames++; }
        WorstGap = Math.Max(WorstGap, gap);
        WorstBack = Math.Max(WorstBack, high - offset);
        high = Math.Max(high, offset);
        if (last is { } was)
        {
            var opened = gap - was.Gap;
            // Closing the gap takes back what had opened; opening it counts only past the end's own growth.
            away = Math.Max(0, away + (opened < 0 ? opened : Math.Max(0, opened - Math.Max(0, extent - was.Extent))));
            WorstRetreat = Math.Max(WorstRetreat, away);
        }
        last = (gap, extent);
    }
}
