namespace AgentBridge.App.Core;

// Where settled turns' timings go: the relay link (RelayFleetLink), once there is one.
public interface ITimingsLink
{
    // Takes nothing out while the relay is not connected: the turns wait for it.
    Task ReportTimingsAsync(Func<IReadOnlyList<TurnTiming>> drain);
    // How long until its once-a-minute gate opens again (AppTimings.DueIn); null while the relay is not connected.
    TimeSpan? TimingsDueIn { get; }
    // Raised (on any thread) as the relay connection comes and goes, among other things.
    event Action? Changed;
}

// #7700 (Battery B5): timing reports go as turns settle, not on a clock. One held by the gate arms one wake for when it opens; one
// settled before the relay link exists (its key still loading), or while it is not connected, goes once it connects.
public sealed class TimingReports(Func<IReadOnlyList<TurnTiming>> drain, Func<bool> pending, Action<TimeSpan?> arm, Action<Action>? post = null)
{
    readonly Action<Action> ui = post ?? (a => a());
    ITimingsLink? link;

    public void LinkMade(ITimingsLink made)
    {
        link = made;
        made.Changed += () => ui(Report);
        Report();
    }

    public void Report()
    {
        arm(null);
        if (link is not { } l || !pending()) { return; }
        var sending = l.ReportTimingsAsync(drain);
        if (pending()) { arm(l.TimingsDueIn); }
        // A turn held while that request was still going is tried again as it ends, not left to the wake (#8832 review).
        if (!sending.IsCompleted) { _ = sending.ContinueWith(_ => ui(Report), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default); }
    }
}
