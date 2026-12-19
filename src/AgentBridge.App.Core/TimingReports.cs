namespace AgentBridge.App.Core;

// Where settled turns' timings go: the relay link (RelayFleetLink), once there is one.
public interface ITimingsLink
{
    Task ReportTimingsAsync(Func<IReadOnlyList<TurnTiming>> drain);
    // How long until its once-a-minute gate opens again (AppTimings.DueIn).
    TimeSpan TimingsDueIn { get; }
}

// #7700 (Battery B5): timing reports go as turns settle, not on a clock. One held by the gate arms one wake for when it opens; one
// settled before the relay link exists (its key still loading) goes when the link is made.
public sealed class TimingReports(Func<IReadOnlyList<TurnTiming>> drain, Func<bool> pending, Action<TimeSpan?> arm)
{
    ITimingsLink? link;

    public void LinkMade(ITimingsLink made)
    {
        link = made;
        Report();
    }

    public void Report()
    {
        arm(null);
        if (link is not { } l) { return; }
        _ = l.ReportTimingsAsync(drain);
        if (pending()) { arm(l.TimingsDueIn); }
    }
}
