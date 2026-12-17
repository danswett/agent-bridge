namespace AgentBridge.App.Core;

public sealed class ScrollStreamMeasure(double offset)
{
    double high = offset;

    public int Frames { get; private set; }
    public int ShortFrames { get; private set; }
    public double WorstGap { get; private set; }
    public double WorstBack { get; private set; }

    public void Observe(double offset, double extent)
    {
        var gap = extent - offset;
        Frames++;
        if (gap > 0.5) { ShortFrames++; }
        WorstGap = Math.Max(WorstGap, gap);
        WorstBack = Math.Max(WorstBack, high - offset);
        high = Math.Max(high, offset);
    }
}
