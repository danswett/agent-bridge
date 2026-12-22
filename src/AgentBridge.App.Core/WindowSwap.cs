namespace AgentBridge.App.Core;

// When the app window may be swapped for a newer version's (#8404, D4): at once if it is not in
// front; otherwise after 30 s with no input; in any case 10 minutes after the version was prepared.
public static class WindowSwapTiming
{
    public static readonly TimeSpan Idle = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan Latest = TimeSpan.FromMinutes(10);

    // How long to wait before asking again; zero means swap now. Input during the wait is seen
    // only when the caller asks again, so a person still typing waits again, up to Latest.
    public static TimeSpan Wait(bool inFront, TimeSpan sinceInput, TimeSpan sincePrepared)
    {
        if (!inFront) { return TimeSpan.Zero; }
        var wait = Min(Idle - sinceInput, Latest - sincePrepared);
        return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
    }

    static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}

public enum HandoverOutcome { Shown, AnotherTakeOver, NotReady, OldStayed }

// The profile's hand-over objects: the next window's own lock (one take-over at a time), its
// "ready" signal to the old window, and the profile's single-instance lock the old one lets go of.
public interface IHandoverSignals
{
    bool ClaimNext();
    void SayReady();
    bool TakeMain(TimeSpan wait);
    // Takes back the ready offer; false once the old window has accepted it and is letting go.
    bool Withdraw();
}

// The swap itself (#8404). The new version's app loads hidden while the old window stays up, says
// it is ready, and shows once the old one has let go of the lock; the old one lets go before it
// closes, so the two overlap for a moment rather than leave a gap (D8: never gone for more than
// 5 s). Whatever fails before the old window lets go, the old window stays and the new one leaves.
public static class WindowHandover
{
    public static readonly TimeSpan Gap = TimeSpan.FromSeconds(5);

    public static HandoverOutcome TakeOver(IHandoverSignals signals, Func<bool> load, Action show, Action<string> log)
    {
        if (!signals.ClaimNext()) { log("window take-over: another take-over is under way; this one leaves"); return HandoverOutcome.AnotherTakeOver; }
        bool loaded;
        try { loaded = load(); }
        catch (Exception error) { log($"window take-over: not ready ({error.GetType().Name}); the old window stays"); return HandoverOutcome.NotReady; }
        if (!loaded) { log("window take-over: not ready; the old window stays"); return HandoverOutcome.NotReady; }
        signals.SayReady();
        // An old window that does not let go within the gap is one that cannot hand over (an
        // older version, or a hung one): it stays, and the supervisor closes it the ordinary way.
        if (!signals.TakeMain(Gap))
        {
            if (signals.Withdraw()) { log($"window take-over: the old window did not let go within {Gap.TotalSeconds:0} s; it stays"); return HandoverOutcome.OldStayed; }
            // Accepted as the gap ran out: the old window is saving its view and will let go (or die,
            // which lets go too), so this one stays to show rather than leave no window at all.
            log("window take-over: the old window accepted as the gap ran out; waiting for it to let go");
            signals.TakeMain(Timeout.InfiniteTimeSpan);
        }
        show();
        log("window take-over: shown");
        return HandoverOutcome.Shown;
    }

    // The old window, once the new one is ready. A view that cannot be saved costs the person
    // their place, not their window: the hand-over goes on.
    public static void HandOver(Action saveView, Action releaseMain, Action close, Action<string> log)
    {
        try { saveView(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { log($"window hand-over: view not saved ({error.GetType().Name})"); }
        releaseMain();
        close();
    }
}
